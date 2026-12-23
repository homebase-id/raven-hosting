using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Homebase.SignupGuard;

/// <summary>
/// Limits how many identities can be created. Creating one takes a pass, and only so many are given.
/// </summary>
/// <remarks>
/// Every decision is one SQLite write transaction, so sign-ups at the same moment cannot both take the last pass. That
/// makes it one instance: servers with a file each would each count their own.
/// </remarks>
public sealed class SignupGuardService
{
    /// <summary>What the security agent searches the logs for. It and the field names never change.</summary>
    public const string AlertMarker = "SIGNUP_GUARD_ALERT";

    public static readonly TimeSpan PassLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan OwnDomainPassLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    /// <summary>How long a recipient may take over an alert</summary>
    public static readonly TimeSpan RecipientPatience = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    private readonly GuardDatabase _database;
    private readonly TimeProvider _time;
    private readonly ILogger<SignupGuardService> _logger;
    private readonly IReadOnlyList<IGuardAlertRecipient> _recipients;
    private volatile NetworkList? _networks;

    /// <param name="recipients">Who gets each alert besides the log</param>
    public SignupGuardService(string databasePath, TimeProvider time, ILogger<SignupGuardService> logger,
        IEnumerable<IGuardAlertRecipient>? recipients = null)
    {
        _database = new GuardDatabase(databasePath);
        _time = time;
        _logger = logger;
        _recipients = recipients?.ToArray() ?? [];
    }

    /// <summary>The list network limits look addresses up in; until there is one, that limit is skipped</summary>
    public void UseNetworks(NetworkList networks) => _networks = networks;

    //
    // Sign-up
    //

    /// <summary>Whether this visitor could sign up now. Only looks: nothing is counted and no pass is given.</summary>
    public async Task<GuardAnswer> CheckAsync(string ip, string server)
    {
        var visitor = VisitorAddress.Parse(ip);
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        var settings = await ReadSettingsAsync(connection, transaction);
        if (settings.Mode == GuardMode.WatchOnly || !IsCounted(settings, Server(server)))
        {
            return GuardAnswer.Pass;
        }
        var over = await OverLimitAsync(connection, transaction, settings, visitor, _networks?.Find(visitor.Ip), Now);
        return AnswerFor(over);
    }

    /// <summary>
    /// Gives a pass for the name, or says why not. Asked again with a pass that is still good for the name, gives the
    /// same one and counts nothing.
    /// </summary>
    public async Task<GuardResult> RequestAsync(SignupRequest request)
    {
        var domain = Domain(request.Domain);
        var server = Server(request.Server);
        var visitor = VisitorAddress.Parse(request.Ip);
        var network = _networks?.Find(visitor.Ip);
        var now = Now;
        var alerts = new List<GuardAlert>();
        GuardResult result;

        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            if (await GoodPassAsync(connection, transaction, request.PassId, domain, now) is { } expires)
            {
                return new GuardResult(GuardAnswer.Pass, request.PassId, expires);
            }

            var settings = await ReadSettingsAsync(connection, transaction);
            var counted = IsCounted(settings, server);
            var over = counted
                ? await OverLimitAsync(connection, transaction, settings, visitor, network, now)
                : null;

            if (over != null && settings.Mode == GuardMode.On)
            {
                // Counted by address and hour, not a row each, so a flood of refusals cannot fill the disk
                await connection.ExecuteAsync(transaction,
                    """
                    INSERT INTO signup_guard_refusals (hour, over_limit, ip, server, times)
                    VALUES (@hour, @over, @ip, @server, 1)
                    ON CONFLICT DO UPDATE SET times = times + 1;
                    """,
                    ("@hour", now - now % (long)Hour.TotalMilliseconds), ("@over", over), ("@ip", visitor.Key),
                    ("@server", server));
                result = new GuardResult(AnswerFor(over));
            }
            else
            {
                var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var expiresAt = now + (long)(request.OwnDomain ? OwnDomainPassLifetime : PassLifetime).TotalMilliseconds;
                await connection.ExecuteAsync(transaction,
                    """
                    INSERT INTO signup_guard_passes (id, domain, server, given_at, expires_at, ip, subnet, network,
                        trusted, counted, over_limit, cookie_id, email, invitation_code)
                    VALUES (@id, @domain, @server, @now, @expires, @ip, @subnet, @network,
                        @trusted, @counted, @over, @cookie, @email, @code);
                    """,
                    ("@id", id), ("@domain", domain), ("@server", server), ("@now", now), ("@expires", expiresAt),
                    ("@ip", visitor.Key), ("@subnet", visitor.Subnet), ("@network", network),
                    ("@trusted", IpRanges.Contain(settings.TrustedIps, visitor.Ip)), ("@counted", counted),
                    ("@over", over), ("@cookie", Note(request.CookieId)), ("@email", Note(request.Email)),
                    ("@code", Note(request.InvitationCode)));
                result = new GuardResult(GuardAnswer.Pass, id, expiresAt);
            }

            if (counted)
            {
                await AddAlertsAsync(connection, transaction, settings, visitor, now, alerts);
            }
            await transaction.CommitAsync();
        }

        Raise(alerts);
        return result;
    }

    /// <summary>
    /// Whether the pass is good for the name, without using it. In Watch only nobody is refused, so having none is fine too.
    /// </summary>
    public async Task<bool> ValidateAsync(string? passId, string domain)
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await GoodPassAsync(connection, transaction, passId, Domain(domain), Now) != null ||
               (await ReadSettingsAsync(connection, transaction)).Mode == GuardMode.WatchOnly;
    }

    /// <summary>
    /// Uses up the pass for the name, once. In Watch only nobody is refused, so having no good pass is fine too.
    /// </summary>
    public async Task<bool> UseAsync(string? passId, string domain)
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        var used = await connection.ExecuteAsync(transaction,
            """
            UPDATE signup_guard_passes SET used_at = @now
            WHERE id = @id AND domain = @domain AND used_at IS NULL AND expires_at > @now;
            """,
            ("@now", Now), ("@id", passId), ("@domain", Domain(domain)));
        var settings = await ReadSettingsAsync(connection, transaction);
        await transaction.CommitAsync();
        return used == 1 || settings.Mode == GuardMode.WatchOnly;
    }

    /// <summary>
    /// Gives the pass back, for a sign-up that failed after using it, so they can try again. It still counts.
    /// </summary>
    public async Task UndoUseAsync(string? passId)
    {
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(null, "UPDATE signup_guard_passes SET used_at = NULL WHERE id = @id;",
            ("@id", passId));
    }

    //
    // Admins
    //

    public async Task<GuardSettings> GetSettingsAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadSettingsAsync(connection, transaction);
    }

    /// <summary>
    /// Changes the settings, noting who changed what. Returns what changed; refused as a whole when any of it cannot be.
    /// </summary>
    public async Task<IReadOnlyList<SettingChange>> ChangeSettingsAsync(Func<GuardSettings, GuardSettings> change, string by)
    {
        var now = Now;
        var changes = new List<SettingChange>();
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            var before = await ReadSettingsAsync(connection, transaction);
            var after = Checked(change(before));
            var old = Values(before);
            foreach (var (name, value) in Values(after))
            {
                if (old[name] == value)
                {
                    continue;
                }
                await connection.ExecuteAsync(transaction,
                    """
                    INSERT INTO signup_guard_settings (name, value) VALUES (@name, @value)
                    ON CONFLICT DO UPDATE SET value = excluded.value;
                    INSERT INTO signup_guard_setting_changes (changed_at, changed_by, setting, old_value, new_value)
                    VALUES (@now, @by, @name, @old, @value);
                    """,
                    ("@name", name), ("@value", value), ("@now", now), ("@by", by), ("@old", old[name]));
                changes.Add(new SettingChange(now, by, name, old[name], value));
            }
            await transaction.CommitAsync();
        }

        Raise(changes.Select(c => c.Setting == ModeName
            ? new GuardAlert("mode_changed", [("mode", c.NewValue), ("by", by)])
            : new GuardAlert("limit_changed",
                [("limit", c.Setting), ("old", Blank(c.OldValue)), ("new", Blank(c.NewValue)), ("by", by)])));
        return changes;

        static string Blank(string value) => value == "" ? "none" : value.Replace('\n', ',');
    }

    /// <summary>Who changed what, newest first</summary>
    public async Task<List<SettingChange>> ChangesAsync(int most = 50)
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command(null,
            """
            SELECT changed_at, changed_by, setting, old_value, new_value FROM signup_guard_setting_changes
            ORDER BY id DESC LIMIT @most;
            """, ("@most", most));
        await using var reader = await command.ExecuteReaderAsync();
        var changes = new List<SettingChange>();
        while (await reader.ReadAsync())
        {
            changes.Add(new SettingChange(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4)));
        }
        return changes;
    }

    /// <summary>How near each limit is, in the order of <see cref="GuardLimits"/></summary>
    public async Task<List<LimitUse>> UseOfLimitsAsync()
    {
        var now = Now;
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);

        var over = new Dictionary<string, int>();
        await using (var command = connection.Command(transaction,
            """
            SELECT over_limit, SUM(times) FROM (
                SELECT over_limit, times FROM signup_guard_refusals WHERE hour > @dayAgo
                UNION ALL
                SELECT over_limit, 1 FROM signup_guard_passes WHERE given_at > @dayAgo AND over_limit IS NOT NULL
            ) GROUP BY over_limit;
            """, ("@dayAgo", Before(now, Day))))
        {
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                over[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        var month = TimeSpan.FromDays(30);
        return
        [
            Use("daily_cap", ((int)await CountAsync(connection, transaction, now, Day), null)),
            Use("hourly_cap", ((int)await CountAsync(connection, transaction, now, Hour), null)),
            Use("ip_per_day", await BusiestAsync("ip", Day)),
            Use("ip_per_30_days", await BusiestAsync("ip", month)),
            Use("subnet_per_day", await BusiestAsync("subnet", Day)),
            Use("network_per_day", await BusiestAsync("network", Day)),
        ];

        LimitUse Use(string name, (int Count, string? Who) use) =>
            new(name, use.Count, use.Who, over.GetValueOrDefault(name));

        async Task<(int, string?)> BusiestAsync(string column, TimeSpan window)
        {
            await using var command = connection.Command(transaction,
                $"""
                SELECT {column}, COUNT(*) AS n FROM signup_guard_passes
                WHERE counted = 1 AND trusted = 0 AND given_at > @since AND {column} IS NOT NULL
                GROUP BY {column} ORDER BY n DESC LIMIT 1;
                """, ("@since", Before(now, window)));
            await using var reader = await command.ExecuteReaderAsync();
            return await reader.ReadAsync()
                ? (reader.GetInt32(1), column == "network" ? $"AS{reader.GetInt64(0)}" : reader.GetString(0))
                : (0, null);
        }
    }

    //
    // Upkeep
    //

    /// <summary>Deletes sign-up records older than <see cref="Retention"/>. The history of settings is kept.</summary>
    public async Task DeleteOldAsync()
    {
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(null,
            """
            DELETE FROM signup_guard_passes WHERE given_at <= @before;
            DELETE FROM signup_guard_refusals WHERE hour <= @before;
            """, ("@before", Before(Now, Retention)));
    }

    /// <summary>Alerts of something found outside the guard, at most once in the given time</summary>
    public async Task AlertAsync(string name, IReadOnlyList<(string Name, string Value)> fields, TimeSpan every)
    {
        var alerts = new List<GuardAlert>();
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            await AddAlertAsync(connection, transaction, name, fields, every, Now, alerts);
            await transaction.CommitAsync();
        }
        Raise(alerts);
    }

    //
    // The limits
    //

    // The first limit the visitor is over, address first, as in GuardLimits; null when there is room
    private static async Task<string?> OverLimitAsync(SqliteConnection connection, SqliteTransaction transaction,
        GuardSettings settings, VisitorAddress visitor, long? network, long now)
    {
        var limits = settings.Limits;
        var trusted = IpRanges.Contain(settings.TrustedIps, visitor.Ip);

        if (!trusted && await FullAsync(limits.IpPerDay, Day, "ip", visitor.Key))
        {
            return "ip_per_day";
        }
        if (!trusted && await FullAsync(limits.IpPer30Days, TimeSpan.FromDays(30), "ip", visitor.Key))
        {
            return "ip_per_30_days";
        }
        if (await FullAsync(limits.DailyCap, Day))
        {
            return "daily_cap";
        }
        if (await FullAsync(limits.HourlyCap, Hour))
        {
            return "hourly_cap";
        }
        if (!trusted && await FullAsync(limits.SubnetPerDay, Day, "subnet", visitor.Subnet))
        {
            return "subnet_per_day";
        }
        if (!trusted && network != null && await FullAsync(limits.NetworkPerDay, Day, "network", network))
        {
            return "network_per_day";
        }
        return null;

        async Task<bool> FullAsync(int? limit, TimeSpan window, string? column = null, object? value = null) =>
            limit != null && await CountAsync(connection, transaction, now, window, column, value) >= limit;
    }

    // Passes given in the last window, used or not. Rolling, not by calendar day: a reset at midnight would let two
    // days' worth through back to back. Trusted addresses count towards the caps only.
    private static Task<long> CountAsync(SqliteConnection connection, SqliteTransaction transaction, long now,
        TimeSpan window, string? column = null, object? value = null) =>
        connection.ScalarAsync(transaction,
            "SELECT COUNT(*) FROM signup_guard_passes WHERE counted = 1 AND given_at > @since" +
            (column == null ? ";" : $" AND trusted = 0 AND {column} = @value;"),
            ("@since", Before(now, window)), ("@value", value));

    private static GuardAnswer AnswerFor(string? overLimit) => overLimit switch
    {
        null => GuardAnswer.Pass,
        "ip_per_day" or "ip_per_30_days" => GuardAnswer.TryLater,
        _ => GuardAnswer.Busy,
    };

    private static async Task<long?> GoodPassAsync(SqliteConnection connection, SqliteTransaction transaction,
        string? passId, string domain, long now)
    {
        if (string.IsNullOrEmpty(passId))
        {
            return null;
        }
        var expires = await connection.ScalarAsync(transaction,
            """
            SELECT expires_at FROM signup_guard_passes
            WHERE id = @id AND domain = @domain AND used_at IS NULL AND expires_at > @now;
            """, ("@id", passId), ("@domain", domain), ("@now", now));
        return expires == 0 ? null : expires;
    }

    //
    // Alerts
    //

    private static async Task AddAlertsAsync(SqliteConnection connection, SqliteTransaction transaction,
        GuardSettings settings, VisitorAddress visitor, long now, List<GuardAlert> alerts)
    {
        if (!settings.Limits.AllSet)
        {
            await AddAlertAsync(connection, transaction, "not_configured", [], Day, now, alerts);
        }
        if (visitor.IsPrivate)
        {
            await AddAlertAsync(connection, transaction, "visitor_ip_private", [], Day, now, alerts);
        }
        await CapAsync("daily_cap", settings.Limits.DailyCap, Day);
        await CapAsync("hourly_cap", settings.Limits.HourlyCap, Hour);

        async Task CapAsync(string name, int? cap, TimeSpan window)
        {
            var count = await CountAsync(connection, transaction, now, window);
            if (cap is not { } max || count * 2 < max)
            {
                return;
            }
            var since = Before(now, window);
            var servers = await TopAsync("server", 10, since);
            var networks = await TopAsync("'AS' || network", 1, since);
            await AddAlertAsync(connection, transaction, name + (count >= max ? "_full" : "_half"),
                [("count", $"{count}"), ("cap", $"{max}"), ("region", servers), ("top_network", networks)], window, now, alerts);
        }

        async Task<string> TopAsync(string column, int most, long since)
        {
            await using var command = connection.Command(transaction,
                $"""
                SELECT {column} AS who, COUNT(*) AS n FROM signup_guard_passes
                WHERE counted = 1 AND given_at > @since AND {column} IS NOT NULL
                GROUP BY who ORDER BY n DESC LIMIT {most};
                """, ("@since", since));
            await using var reader = await command.ExecuteReaderAsync();
            var top = new List<string>();
            while (await reader.ReadAsync())
            {
                top.Add($"{reader.GetString(0)}:{reader.GetInt64(1)}");
            }
            return top.Count == 0 ? "unknown" : string.Join(',', top);
        }
    }

    // At most once in the given time for each event, across restarts
    private static async Task AddAlertAsync(SqliteConnection connection, SqliteTransaction transaction, string name,
        IReadOnlyList<(string, string)> fields, TimeSpan every, long now, List<GuardAlert> alerts)
    {
        var due = await connection.ExecuteAsync(transaction,
            """
            INSERT INTO signup_guard_alerts (event, logged_at) VALUES (@event, @now)
            ON CONFLICT DO UPDATE SET logged_at = excluded.logged_at WHERE logged_at <= @before;
            """, ("@event", name), ("@now", now), ("@before", Before(now, every)));
        if (due == 1)
        {
            alerts.Add(new GuardAlert(name, fields));
        }
    }

    // Once what they say is saved: always to the log, and to each recipient without waiting for it
    private void Raise(IEnumerable<GuardAlert> alerts)
    {
        foreach (var alert in alerts)
        {
            _logger.LogWarning("{Marker} {Alert}", AlertMarker, alert);
            foreach (var recipient in _recipients)
            {
                _ = Task.Run(() => SendAsync(recipient, alert));
            }
        }
    }

    private async Task SendAsync(IGuardAlertRecipient recipient, GuardAlert alert)
    {
        try
        {
            using var patience = new CancellationTokenSource(RecipientPatience);
            await recipient.SendAsync(alert, patience.Token).WaitAsync(patience.Token);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not send sign-up guard alert {Event} to {Recipient}", alert.Event,
                recipient.GetType().Name);
        }
    }

    //
    // Settings, one row each by name; none, or an empty value, is not set
    //

    private const string ModeName = "mode";
    private const string TrustedName = "trusted_ips";
    private const string UncountedName = "uncounted_servers";

    private static Dictionary<string, string> Values(GuardSettings settings)
    {
        var values = settings.Limits.All.ToDictionary(l => l.Name,
            l => l.Value?.ToString(CultureInfo.InvariantCulture) ?? "");
        values[TrustedName] = string.Join('\n', settings.TrustedIps);
        values[UncountedName] = string.Join('\n', settings.UncountedServers);
        values[ModeName] = settings.Mode == GuardMode.On ? "on" : "watch_only";
        return values;
    }

    private static async Task<GuardSettings> ReadSettingsAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        var values = new Dictionary<string, string>();
        await using var command = connection.Command(transaction, "SELECT name, value FROM signup_guard_settings;");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return new GuardSettings(
            values.GetValueOrDefault(ModeName) == "on" ? GuardMode.On : GuardMode.WatchOnly,
            new GuardLimits(Limit("daily_cap"), Limit("hourly_cap"), Limit("ip_per_day"), Limit("ip_per_30_days"),
                Limit("subnet_per_day"), Limit("network_per_day")),
            Lines(TrustedName), Lines(UncountedName));

        int? Limit(string name) =>
            values.GetValueOrDefault(name) is { Length: > 0 } value ? int.Parse(value, CultureInfo.InvariantCulture) : null;

        string[] Lines(string name) =>
            values.GetValueOrDefault(name)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private static GuardSettings Checked(GuardSettings settings)
    {
        foreach (var (name, value) in settings.Limits.All)
        {
            if (value is < 1)
            {
                throw new InvalidGuardInputException($"{name} must be 1 or more");
            }
        }
        if (settings.Mode == GuardMode.On && !settings.Limits.AllSet)
        {
            throw new InvalidGuardInputException("Every limit must be set while the guard is on");
        }
        return settings with
        {
            TrustedIps = settings.TrustedIps.Select(IpRanges.Normalize).Distinct().ToArray(),
            UncountedServers = settings.UncountedServers.Select(Server).Distinct().ToArray(),
        };
    }

    //

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static long Before(long now, TimeSpan window) => now - (long)window.TotalMilliseconds;

    private static bool IsCounted(GuardSettings settings, string server) => !settings.UncountedServers.Contains(server);

    private static string Domain(string? name) => HostName(name, "domain");

    private static string Server(string? name) => HostName(name, "server");

    // As DNS compares them. The server's goes in the log, so it is held to what a host name can be.
    private static string HostName(string? name, string what)
    {
        var normalized = name?.Trim().ToLowerInvariant() ?? "";
        return normalized.Length is > 0 and <= 253 && normalized.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.')
            ? normalized
            : throw new InvalidGuardInputException($"{what} is not a domain name");
    }

    // What a visitor typed, kept for looking into abuse; cut rather than refused, since nothing depends on it
    private static string? Note(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { Length: > 320 } much ? much[..320] : text.Trim();
}

using System.Net;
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
public sealed partial class SignupGuardService
{
    /// <summary>What the security agent searches the logs for. It and the field names never change.</summary>
    public const string AlertMarker = "SIGNUP_GUARD_ALERT";

    public static readonly TimeSpan PassLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan OwnDomainPassLifetime = TimeSpan.FromDays(7);

    /// <summary>How long a pass given back or given again is good for, and the most it is ever good for after its usual time</summary>
    public static readonly TimeSpan RetryTime = TimeSpan.FromMinutes(15);

    /// <summary>The most passes kept from one address in 24 hours where no limit stops them: in Watch only, and for a test server</summary>
    public const int MostKeptPerIp = 1000;

    /// <summary>The same from all addresses together, since someone can have very many; and the most refusals kept by address</summary>
    public const int MostKept = 10_000;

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

    // SQLite has one writer at a time, and waiting for it there holds a thread each: many sign-ups at once would leave
    // none for the rest of the service. So they wait here.
    private readonly SemaphoreSlim _writer = new(1);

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

    /// <summary>"AT&amp;T Enterprises, LLC (AS7018)" for AS7018, as people read it; as it is without the list or a name</summary>
    public string NetworkName(string network) =>
        network.StartsWith("AS", StringComparison.Ordinal) && long.TryParse(network[2..], out var number) &&
        _networks?.NameOf(number) is { } name
            ? $"{name} ({network})"
            : network;

    //
    // Sign-up
    //

    /// <summary>Whether this visitor could sign up now. No pass is given, and nothing counts towards a limit.</summary>
    /// <param name="passId">The pass they already have, if any: while it is good they can go on, whatever the limits are at</param>
    public async Task<GuardAnswer> CheckAsync(string? ip, string? server, string? passId = null)
    {
        var visitor = VisitorAddress.Parse(ip);
        string? over;
        await using var connection = await _database.OpenAsync();
        await using (connection.BeginTransaction(deferred: true))
        {
            var settings = await ReadSettingsAsync(connection);
            if (NeverRefuses(settings, Server(server)) ||
                await GoodPassAsync(connection, settings, passId, null, Server(server), Now) != null)
            {
                return GuardAnswer.Pass;
            }
            over = await OverLimitAsync(connection, settings, visitor, _networks?.Find(visitor.Ip), Now);
        }
        if (over != null)
        {
            // They are not shown the form, so this is the only time they are heard of
            using (await WriterAsync(default))
            {
                await CountRefusalAsync(connection, over, visitor, Server(server), Now);
            }
        }
        return AnswerFor(over);
    }

    // By address and hour, not a row each, so a flood of refusals cannot fill the disk
    private static Task CountRefusalAsync(SqliteConnection connection, string over, VisitorAddress visitor, string server, long now) =>
        connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_refusals (hour, over_limit, ip, server, times)
            VALUES (@hour, @over,
                CASE WHEN (SELECT COUNT(*) FROM signup_guard_refusals WHERE hour > @dayAgo) < @most
                    THEN @ip ELSE 'other' END,
                @server, 1)
            ON CONFLICT DO UPDATE SET times = times + 1;
            """,
            ("@hour", now - now % (long)Hour.TotalMilliseconds), ("@over", over), ("@ip", visitor.Key),
            ("@server", server), ("@dayAgo", Before(now, Day)), ("@most", MostKept));

    /// <summary>
    /// Gives a pass for the name, or says why not. Asked again with a pass that is still good for the name, or from the
    /// same address when the answer with the pass was lost, gives the same one and counts nothing.
    /// </summary>
    public async Task<GuardResult> RequestAsync(SignupRequest request, CancellationToken cancellationToken = default)
    {
        var domain = Domain(request.Domain);
        var server = Server(request.Server);
        var visitor = VisitorAddress.Parse(request.Ip);
        var network = _networks?.Find(visitor.Ip);
        var alerts = new List<GuardAlert>();
        GuardResult result;

        using (await WriterAsync(cancellationToken))
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            // Only now: one that waited here for a reset must count after it
            var now = Now;
            var settings = await ReadSettingsAsync(connection);
            if ((await GoodPassAsync(connection, settings, request.PassId, domain, server, now) ??
                 await UnusedPassAsync(connection, settings, visitor, domain, server, now)) is { } held)
            {
                // With time enough left to go on with it
                var until = Math.Max(held.ExpiresAt, Math.Min(held.LongestUntil, now + (long)RetryTime.TotalMilliseconds));
                await connection.ExecuteAsync("UPDATE signup_guard_passes SET expires_at = @until WHERE id = @id;",
                    ("@until", until), ("@id", held.Id));
                await transaction.CommitAsync();
                return new GuardResult(GuardAnswer.Pass, held.Id, until);
            }

            var counted = IsCounted(settings, server);
            var over = counted
                ? await OverLimitAsync(connection, settings, visitor, network, now)
                : null;

            if (over != null && settings.Mode == GuardMode.On)
            {
                await CountRefusalAsync(connection, over, visitor, server, now);
                result = new GuardResult(AnswerFor(over));
            }
            else
            {
                var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                var expiresAt = now + (long)Lifetime(request).TotalMilliseconds;
                if (NeverRefuses(settings, server) && await IsFloodAsync(connection, visitor, counted, now))
                {
                    // Nobody is refused, but a flood must not fill the disk: this one is not kept
                    return new GuardResult(GuardAnswer.Pass, id, expiresAt);
                }
                await connection.ExecuteAsync(
                    """
                    INSERT INTO signup_guard_passes (id, domain, server, given_at, expires_at, longest_until, ip, subnet, network,
                        trusted, counted, over_limit, cookie_id, email, invitation_code)
                    VALUES (@id, @domain, @server, @now, @expires, @longest, @ip, @subnet, @network,
                        @trusted, @counted, @over, @cookie, @email, @code);
                    """,
                    ("@id", id), ("@domain", domain), ("@server", server), ("@now", now), ("@expires", expiresAt),
                    // It can be made longer, but not again and again: passes could be saved up, to go over the caps all at once
                    ("@longest", expiresAt + (long)RetryTime.TotalMilliseconds),
                    ("@ip", visitor.Key), ("@subnet", visitor.Subnet), ("@network", network),
                    ("@trusted", IpRanges.Contain(settings.TrustedIps, visitor.Ip)), ("@counted", counted),
                    ("@over", over), ("@cookie", Note(request.CookieId)), ("@email", Note(request.Email)),
                    ("@code", Note(request.InvitationCode)));
                result = new GuardResult(GuardAnswer.Pass, id, expiresAt);
            }

            if (counted)
            {
                await AddAlertsAsync(connection, settings, visitor, now, alerts);
            }
            await transaction.CommitAsync();
        }

        Raise(alerts);
        return result;
    }

    /// <summary>
    /// Whether the pass is good for the name, without using it. In Watch only and on a test server nobody is refused, so having none is fine too.
    /// </summary>
    /// <param name="server">Who asks: a pass is good only on the identity host it was given for</param>
    public async Task<bool> ValidateAsync(string? passId, string? domain, string? server)
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        var settings = await ReadSettingsAsync(connection);
        return await GoodPassAsync(connection, settings, passId, Domain(domain), Server(server), Now) != null ||
               NeverRefuses(settings, Server(server));
    }

    /// <summary>
    /// Uses up the pass for the name, once. In Watch only and on a test server nobody is refused, so having no good pass is fine too.
    /// </summary>
    /// <param name="server">Who asks: a pass is good only on the identity host it was given for</param>
    /// <param name="cancellationToken">Ended when the host stops waiting: it then gives the pass back, and one used after
    /// that would stay used</param>
    /// <param name="facts">What else to tell of the new identity, by the names of <see cref="GuardAlert.NewIdentity"/></param>
    public async Task<bool> UseAsync(string? passId, string? domain, string? server,
        CancellationToken cancellationToken = default, IReadOnlyList<(string Name, string Value)>? facts = null)
    {
        using var writer = await WriterAsync(cancellationToken);
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        // Getting here may have meant waiting for another write
        cancellationToken.ThrowIfCancellationRequested();
        var settings = await ReadSettingsAsync(connection);
        var held = await GoodPassAsync(connection, settings, passId, Domain(domain), Server(server), Now);
        if (held != null)
        {
            // How it counted then is kept, for when passes are judged again: by then the lists may have changed
            await connection.ExecuteAsync(
                "UPDATE signup_guard_passes SET used_at = @now, used_counted = counted, used_on = @on WHERE id = @id;",
                ("@now", Now), ("@on", IsOn(settings)), ("@id", held.Id));
        }
        else if (!NeverRefuses(settings, Server(server)))
        {
            return false;
        }
        if (IsCounted(settings, Server(server)))
        {
            // For the reports, with or without a pass. One name is one identity, however often its sign-up is tried.
            await connection.ExecuteAsync(
                """
                INSERT INTO signup_guard_identities (domain, server, created_at, pass_id) VALUES (@domain, @server, @now, @id)
                ON CONFLICT DO NOTHING;
                """, ("@domain", Domain(domain)), ("@server", Server(server)), ("@now", Now), ("@id", passId));
        }
        await NoteSignupAsync(connection, Domain(domain), null, passId,
            [("server", Server(server)), ("test", IsCounted(settings, Server(server)) ? "no" : "yes"), .. facts ?? []]);
        await transaction.CommitAsync();
        return true;
    }

    /// <summary>
    /// Gives the pass back, for a sign-up that failed after using it, so they can try again: it is good for
    /// <see cref="RetryTime"/>, but never longer after its usual time than that. It still counts.
    /// </summary>
    public async Task UndoUseAsync(string? passId, string? domain, string? server)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            """
            UPDATE signup_guard_passes SET used_at = NULL, expires_at = max(expires_at, min(longest_until, @retry))
            WHERE id = @id AND domain = @domain AND server = @server AND used_at IS NOT NULL;
            DELETE FROM signup_guard_identities WHERE domain = @domain AND server = @server AND pass_id IS @id;
            DELETE FROM signup_guard_news WHERE event = 'new_identity' AND identity = @domain AND pass_id IS @id;
            """,
            ("@id", passId), ("@domain", Domain(domain)), ("@server", Server(server)), ("@retry", Now + (long)RetryTime.TotalMilliseconds));
    }

    //
    // Admins
    //

    public async Task<GuardSettings> GetSettingsAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadSettingsAsync(connection);
    }

    /// <summary>Whether signing up on this identity host takes an invitation code, whatever the guard's mode</summary>
    public async Task<bool> IsCodeRequiredAsync(string? server) =>
        !(await GetSettingsAsync()).CodeOptionalServers.Contains(Server(server));

    public Task<IReadOnlyList<SettingChange>> SetCodeRequiredAsync(string? server, bool required, string by)
    {
        var name = Server(server);
        return ChangeSettingsAsync(s => s with
        {
            CodeOptionalServers = required
                ? s.CodeOptionalServers.Where(o => o != name).ToArray()
                : [.. s.CodeOptionalServers, name],
        }, by);
    }

    /// <summary>The identity hosts someone signed up on in the last <see cref="Retention"/>, or that are in a setting</summary>
    public async Task<IReadOnlyList<string>> ServersAsync()
    {
        var settings = await GetSettingsAsync();
        var servers = new SortedSet<string>([.. settings.UncountedServers, .. settings.CodeOptionalServers], StringComparer.Ordinal);
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command("SELECT DISTINCT server FROM signup_guard_passes;");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            servers.Add(reader.GetString(0));
        }
        return [.. servers];
    }

    /// <summary>
    /// Changes the settings, noting who changed what. Returns what changed; refused as a whole when any of it cannot be.
    /// </summary>
    public async Task<IReadOnlyList<SettingChange>> ChangeSettingsAsync(Func<GuardSettings, GuardSettings> change, string by)
    {
        var now = Now;
        var changes = new List<SettingChange>();
        var alerts = new List<GuardAlert>();
        using (await WriterAsync(default))
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            var before = await ReadSettingsAsync(connection);
            var after = Checked(change(before));
            var old = Values(before);
            foreach (var (name, value) in Values(after))
            {
                if (old[name] == value)
                {
                    continue;
                }
                await connection.ExecuteAsync(
                    """
                    INSERT INTO signup_guard_settings (name, value) VALUES (@name, @value)
                    ON CONFLICT DO UPDATE SET value = excluded.value;
                    INSERT INTO signup_guard_setting_changes (changed_at, changed_by, setting, old_value, new_value)
                    VALUES (@now, @by, @name, @old, @value);
                    """,
                    ("@name", name), ("@value", value), ("@now", now), ("@by", by), ("@old", old[name]));
                // A new cap alerts anew when it fills, however recently the old one did
                await connection.ExecuteAsync(
                    "DELETE FROM signup_guard_alerts WHERE event IN (@name || '_half', @name || '_full');", ("@name", name));
                changes.Add(new SettingChange(now, by, name, old[name], value));
            }
            var turnedOn = before.Mode == GuardMode.WatchOnly && after.Mode == GuardMode.On;
            if (turnedOn ||
                !before.TrustedIps.SequenceEqual(after.TrustedIps) ||
                !before.UncountedServers.SequenceEqual(after.UncountedServers))
            {
                await JudgeAgainAsync(connection, after, everyone: turnedOn, now);
                // The caps may have room again, and then fill anew
                await connection.ExecuteAsync(
                    "DELETE FROM signup_guard_alerts WHERE event IN ('daily_cap_half', 'daily_cap_full', 'hourly_cap_half', 'hourly_cap_full');");
            }
            if (changes.Count > 0)
            {
                // One that is full from now on refuses people before any sign-up could say so
                await AddCapAlertsAsync(connection, after, now, alerts);
            }
            await transaction.CommitAsync();
        }

        Raise(changes.Select(c => c.Setting == ModeName
            ? new GuardAlert("mode_changed", [("mode", c.NewValue), ("by", by)])
            : new GuardAlert("limit_changed",
                [("limit", c.Setting), ("old", Shown(c, c.OldValue)), ("new", Shown(c, c.NewValue)), ("by", by), .. Servers(c)])).Concat(alerts));
        return changes;

        // A list of servers also says which were added and taken off: they are the identity hosts, nobody's own
        static IEnumerable<(string, string)> Servers(SettingChange change)
        {
            if (change.Setting is not (UncountedName or CodeOptionalName))
            {
                yield break;
            }
            var old = Listed(change.OldValue);
            var now = Listed(change.NewValue);
            if (now.Except(old).ToList() is { Count: > 0 } added)
            {
                yield return ("added", string.Join(",", added));
            }
            if (old.Except(now).ToList() is { Count: > 0 } removed)
            {
                yield return ("removed", string.Join(",", removed));
            }
        }
        static string[] Listed(string value) => value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Of a list of addresses only how long it is: alerts never have anyone's address in them, and the admin page has the rest
        static string Shown(SettingChange change, string value) => value == "" ? "none"
            : new GuardLimits().All.Any(l => l.Name == change.Setting) ? value
            : $"{value.Split('\n').Length}_listed";
    }

    /// <summary>
    /// Starts a limit's count again, for everyone: what was given until now no longer counts towards it. Returns how many
    /// that were, or for a limit per address, subnet or network, how many the busiest had.
    /// </summary>
    public async Task<int> ResetLimitAsync(string? limit, string by)
    {
        var rule = Rules.SingleOrDefault(r => r.Name == limit) ?? throw new InvalidGuardInputException("There is no such limit");
        var used = (await UseOfLimitsAsync()).Single(u => u.Name == rule.Name).Used;
        await ResetAsync($"reset {rule.Name}", $"{used}", "0", rule.Name, by, async connection =>
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO signup_guard_resets (name, reset_at) VALUES (@name, @now)
                ON CONFLICT DO UPDATE SET reset_at = excluded.reset_at;
                DELETE FROM signup_guard_alerts WHERE event IN (@name || '_half', @name || '_full');
                """, ("@name", rule.Name), ("@now", Now));
            return true;
        });
        return used;
    }

    /// <summary>
    /// Makes the sign-ups from an address or range so far no longer count towards the limits per address, subnet and
    /// network. They still count towards the two caps. Returns how many that were.
    /// </summary>
    public async Task<int> ClearAddressesAsync(string? range, string by)
    {
        var normalized = IpRanges.Normalize(range ?? "");
        var cleared = 0;
        await ResetAsync(ClearedAddresses, normalized, "cleared", "addresses", by, async connection =>
        {
            var addresses = new List<string>();
            await using (var command = connection.Command(
                "SELECT DISTINCT ip FROM signup_guard_passes WHERE cleared = 0 AND given_at > @since;",
                ("@since", Before(Now, Rules.Max(r => r.Window)))))
            {
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    addresses.Add(reader.GetString(0));
                }
            }
            // An IPv6 one is kept as its /64
            foreach (var ip in addresses.Where(ip => IpRanges.Contain([normalized], IPAddress.Parse(ip.Split('/')[0]))))
            {
                cleared += await connection.ExecuteAsync(
                    "UPDATE signup_guard_passes SET cleared = 1 WHERE cleared = 0 AND ip = @ip;", ("@ip", ip));
            }
            return cleared > 0;
        });
        return cleared;
    }

    private const string ClearedAddresses = "reset addresses";

    // With a note of who did it, and an alert; neither when there was nothing to do. The alert has no address in it.
    private async Task ResetAsync(string setting, string old, string value, string what, string by,
        Func<SqliteConnection, Task<bool>> reset)
    {
        using (await WriterAsync(default))
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            if (!await reset(connection))
            {
                return;
            }
            await connection.ExecuteAsync(
                """
                INSERT INTO signup_guard_setting_changes (changed_at, changed_by, setting, old_value, new_value)
                VALUES (@now, @by, @setting, @old, @value);
                """, ("@now", Now), ("@by", by), ("@setting", setting), ("@old", old), ("@value", value));
            await transaction.CommitAsync();
        }
        Raise([new GuardAlert("limit_reset", [("limit", what), ("by", by)])]);
    }

    private static async Task<Dictionary<string, long>> ResetsAsync(SqliteConnection connection)
    {
        await using var command = connection.Command("SELECT name, reset_at FROM signup_guard_resets;");
        await using var reader = await command.ExecuteReaderAsync();
        var resets = new Dictionary<string, long>();
        while (await reader.ReadAsync())
        {
            resets.Add(reader.GetString(0), reader.GetInt64(1));
        }
        return resets;
    }

    /// <summary>Who changed what, newest first</summary>
    public async Task<List<SettingChange>> ChangesAsync(int most = 50)
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command(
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
        await using (var command = connection.Command(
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

        // In Watch only all of it, to choose limits by; once on, what counts towards them
        var withOver = (await ReadSettingsAsync(connection)).Mode == GuardMode.WatchOnly;
        var uses = new List<LimitUse>();
        foreach (var (name, _) in new GuardLimits().All)
        {
            var rule = RuleOf(name);
            var (who, count) = rule.Column == null
                ? (null, (int)await CountAsync(connection, now, rule, withOver: withOver))
                : (await TopAsync(connection, rule.Column, 1, now, rule, withTrusted: false, withOver))
                    .Select(t => ((string?)t.Who, t.Count)).FirstOrDefault();
            uses.Add(new LimitUse(name, count, rule.Column == "network" && who != null ? NetworkName(who) : who,
                over.GetValueOrDefault(name)));
        }
        return uses;
    }

    //
    // Upkeep
    //

    /// <summary>Deletes sign-up records older than <see cref="Retention"/>. The history of settings is kept.</summary>
    public async Task DeleteOldAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await connection.ExecuteAsync(
            $"""
            INSERT INTO signup_guard_totals (name, value)
                SELECT @total, COUNT(*) FROM signup_guard_identities WHERE created_at <= @before AND {NotATestServer}
                ON CONFLICT DO UPDATE SET value = value + excluded.value;
            DELETE FROM signup_guard_identities WHERE created_at <= @before;
            DELETE FROM signup_guard_problems WHERE day <= @before;
            UPDATE signup_guard_setting_changes SET old_value = 'deleted'
                WHERE setting = '{ClearedAddresses}' AND changed_at <= @before AND old_value <> 'deleted';
            DELETE FROM signup_guard_passes WHERE given_at <= @before;
            DELETE FROM signup_guard_refusals WHERE hour <= @before;
            """, ("@before", Before(Now, Retention)), ("@total", TotalName),
            TestServers(await ReadSettingsAsync(connection)));
        await transaction.CommitAsync();
    }

    /// <summary>Alerts of something found outside the guard, each time</summary>
    public void Alert(GuardAlert alert) => Raise([alert]);

    /// <summary>Alerts of something found outside the guard, at most once in the given time</summary>
    public async Task AlertAsync(string name, IReadOnlyList<(string Name, string Value)> fields, TimeSpan every)
    {
        await using var connection = await _database.OpenAsync();
        if (await IsDueAsync(connection, name, every, Now))
        {
            Raise([new GuardAlert(name, fields)]);
        }
    }

    //
    // The limits
    //

    /// <param name="Column">What a visitor is counted by; null for a cap, which counts everyone</param>
    private sealed record Rule(string Name, TimeSpan Window, string? Column = null);

    // In the order they are checked: the address first, so that someone over their own limit is told so
    private static readonly Rule[] Rules =
    [
        new("ip_per_day", Day, "ip"),
        new("ip_per_30_days", TimeSpan.FromDays(30), "ip"),
        new("daily_cap", Day),
        new("hourly_cap", Hour),
        new("subnet_per_day", Day, "subnet"),
        new("network_per_day", Day, "network"),
    ];

    private static Rule RuleOf(string limit) => Rules.Single(r => r.Name == limit);

    private async Task<IDisposable> WriterAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken);
        return new Turn(_writer);
    }

    private sealed class Turn(SemaphoreSlim writer) : IDisposable
    {
        public void Dispose() => writer.Release();
    }

    // Whether more passes were given, where no limit stops them, than are worth keeping
    private static async Task<bool> IsFloodAsync(SqliteConnection connection, VisitorAddress visitor, bool counted, long now) =>
        await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_passes WHERE ip = @ip AND given_at > @since;",
            ("@ip", visitor.Key), ("@since", Before(now, Day))) >= MostKeptPerIp ||
        await connection.ScalarAsync(
            "SELECT COUNT(*) FROM signup_guard_passes WHERE counted = @counted AND given_at > @since;",
            ("@counted", counted), ("@since", Before(now, Day))) >= MostKept;

    private sealed record GivenPass(string Id, long At, string Ip, string Subnet, long? Network, bool Trusted, bool Counted,
        string? Over, bool Used, bool UsedCounted, bool UsedOn, bool Cleared);

    // Goes over the passes already given as if these had been the settings then. When the guard is turned on, everyone's: in
    // Watch only they were given under other limits, or none, so a flood would fill the caps for everyone else, and its
    // passes would stay good. Otherwise only those of a server or address that joined or left its list. One used
    // while the guard was on stays counted whatever happens: that identity was made, within the limits. One used on a
    // test server never counts.
    private static async Task JudgeAgainAsync(SqliteConnection connection, GuardSettings settings, bool everyone, long now)
    {
        var most = settings.Limits.All.ToDictionary(l => l.Name, l => l.Value);
        var resets = await ResetsAsync(connection);
        var trustedByIp = new Dictionary<string, bool>();
        var kept = new List<GivenPass>();
        var moved = new List<GivenPass>();
        var judged = new List<(GivenPass Before, GivenPass After)>();
        await using (var command = connection.Command(
            """
            SELECT id, given_at, ip, subnet, network, trusted, counted, over_limit, used_at IS NOT NULL, server,
                coalesce(used_counted, 0), coalesce(used_on, 0), cleared
            FROM signup_guard_passes WHERE given_at > @since ORDER BY given_at, rowid;
            """, ("@since", Before(now, Rules.Max(r => r.Window)))))
        {
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var before = new GivenPass(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetBoolean(5), reader.GetBoolean(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetBoolean(8), reader.GetBoolean(10), reader.GetBoolean(11), reader.GetBoolean(12));
                if (!trustedByIp.TryGetValue(before.Ip, out var trusted))
                {
                    // An IPv6 one is kept as its /64
                    trustedByIp[before.Ip] = trusted =
                        IpRanges.Contain(settings.TrustedIps, IPAddress.Parse(before.Ip.Split('/')[0]));
                }
                var after = before with
                {
                    Trusted = trusted,
                    Counted = IsCounted(settings, reader.GetString(9)) && (before.UsedCounted || !before.Used),
                };
                if ((!everyone && after == before) || (before is { Used: true, Over: null } && (before.UsedOn || !everyone)))
                {
                    kept.Add(after);
                    if (after != before)
                    {
                        moved.Add(after);
                    }
                }
                else
                {
                    judged.Add((before, after));
                }
            }
        }

        foreach (var pass in moved)
        {
            await SaveAsync(pass);
        }

        // Those that stay take their room first, whenever they were given; the others get what is left
        var given = new Dictionary<(string Rule, object? Value, bool BeforeReset, bool Cleared), List<long>>();
        foreach (var pass in kept.Where(p => p is { Counted: true, Over: null }))
        {
            foreach (var (_, times) in Counts(pass))
            {
                times.Add(pass.At);
            }
        }
        foreach (var (before, pass) in judged)
        {
            var counts = pass.Counted ? Counts(pass) : [];
            var over = counts.FirstOrDefault(c => most[c.Rule.Name] is { } limit && IsFull(c.Times, pass.At, limit, c.Rule.Window)).Rule;
            if (over == null)
            {
                counts.ForEach(c => c.Times.Insert(FirstAfter(c.Times, pass.At), pass.At));
            }
            if (pass with { Over = over?.Name } is var after && after != before)
            {
                await SaveAsync(after);
            }
        }
        return;

        List<(Rule Rule, List<long> Times)> Counts(GivenPass pass)
        {
            var counts = new List<(Rule, List<long>)>();
            foreach (var rule in Rules)
            {
                object? value = rule.Column switch
                {
                    "ip" => pass.Ip,
                    "subnet" => pass.Subnet,
                    "network" => pass.Network,
                    _ => null,
                };
                if (rule.Column != null && (value == null || pass.Trusted))
                {
                    continue;
                }
                // Before a reset, or cleared, they are held to the limit too, but take no room from the others
                var key = (rule.Name, value, pass.At <= resets.GetValueOrDefault(rule.Name), rule.Column != null && pass.Cleared);
                if (!given.TryGetValue(key, out var times))
                {
                    given[key] = times = [];
                }
                counts.Add((rule, times));
            }
            return counts;
        }

        Task SaveAsync(GivenPass pass) => connection.ExecuteAsync(
            "UPDATE signup_guard_passes SET counted = @counted, trusted = @trusted, over_limit = @over WHERE id = @id;",
            ("@counted", pass.Counted), ("@trusted", pass.Trusted), ("@over", pass.Over), ("@id", pass.Id));
    }

    // Whether one more at this time would put more than the limit in some window with it in
    private static bool IsFull(List<long> times, long at, int limit, TimeSpan window)
    {
        var length = (long)window.TotalMilliseconds;
        for (var first = FirstAfter(times, at - length); limit <= times.Count - first && times[first] < at + length; first++)
        {
            if (Math.Max(times[first + limit - 1], at) - Math.Min(times[first], at) < length)
            {
                return true;
            }
        }
        return false;
    }

    // Where the times after this one start; they are in order
    private static int FirstAfter(List<long> times, long at)
    {
        var (low, high) = (0, times.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (times[middle] <= at)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }

    // The first limit the visitor is over; null when there is room
    private static async Task<string?> OverLimitAsync(SqliteConnection connection, GuardSettings settings,
        VisitorAddress visitor, long? network, long now)
    {
        var limits = settings.Limits.All.ToDictionary(l => l.Name, l => l.Value);
        var trusted = IpRanges.Contain(settings.TrustedIps, visitor.Ip);
        foreach (var rule in Rules)
        {
            object? value = rule.Column switch
            {
                "ip" => visitor.Key,
                "subnet" => visitor.Subnet,
                "network" => network,
                _ => null,
            };
            var applies = rule.Column == null || (!trusted && value != null);
            if (applies && limits[rule.Name] is { } limit && await CountAsync(connection, now, rule, value) >= limit)
            {
                return rule.Name;
            }
        }
        return null;
    }

    // Passes given in the last window, used or not. Rolling, not by calendar day: a reset at midnight would let two
    // days' worth through back to back. Trusted addresses count towards the caps only. Passes given over a limit, in Watch
    // only, are left out: they end when the guard is turned on, which must not start with the caps full of them.
    private static Task<long> CountAsync(SqliteConnection connection, long now,
        Rule rule, object? value = null, bool withOver = false) =>
        connection.ScalarAsync(
            "SELECT COUNT(*) FROM signup_guard_passes WHERE counted = 1 AND given_at > " + Since +
            (withOver ? "" : " AND over_limit IS NULL") +
            (rule.Column == null ? ";" : $" AND trusted = 0 AND cleared = 0 AND {rule.Column} = @value;"),
            ("@since", Before(now, rule.Window)), ("@rule", rule.Name), ("@value", value));

    // The start of the window, or when an admin reset the limit in it
    private const string Since =
        "max(@since, coalesce((SELECT reset_at FROM signup_guard_resets WHERE name = @rule), 0))";

    private static GuardAnswer AnswerFor(string? overLimit) => overLimit == null
        ? GuardAnswer.Pass
        : RuleOf(overLimit).Column == "ip" ? GuardAnswer.TryLater : GuardAnswer.Busy;

    // Who or what the most passes went to in the window, most first; networks as AS64500
    private static async Task<List<(string Who, int Count)>> TopAsync(SqliteConnection connection, string column, int most,
        long now, Rule rule, bool withTrusted, bool withOver = false)
    {
        await using var command = connection.Command(
            $"""
            SELECT {(column == "network" ? "'AS' || network" : column)} AS who, COUNT(*) AS n FROM signup_guard_passes
            WHERE counted = 1 {(withOver ? "" : "AND over_limit IS NULL")} {(withTrusted ? "" : "AND trusted = 0 AND cleared = 0")} AND given_at > {Since} AND {column} IS NOT NULL
            GROUP BY who ORDER BY n DESC LIMIT @most;
            """, ("@since", Before(now, rule.Window)), ("@rule", rule.Name), ("@most", most));
        await using var reader = await command.ExecuteReaderAsync();
        var top = new List<(string, int)>();
        while (await reader.ReadAsync())
        {
            top.Add((reader.GetString(0), reader.GetInt32(1)));
        }
        return top;
    }

    private sealed record HeldPass(string Id, long LongestUntil, long ExpiresAt);

    // A pass that can still be used on this host. One given over a limit, in Watch only, is not once the guard is on:
    // the ones collected before it was turned on would go round it.
    private const string StillGood =
        "server = @server AND used_at IS NULL AND expires_at > @now AND (@on = 0 OR over_limit IS NULL)";

    // The pass, when it is good for the name, or with no name for any
    private static Task<HeldPass?> GoodPassAsync(SqliteConnection connection, GuardSettings settings,
        string? passId, string? domain, string server, long now) =>
        HeldPassAsync(connection, $"id = @id AND (@domain IS NULL OR domain = @domain) AND {StillGood}",
            ("@id", passId), ("@domain", domain), ("@server", server), ("@now", now), ("@on", IsOn(settings)));

    // The one this address was already given for the name: its answer may never have reached them
    private static Task<HeldPass?> UnusedPassAsync(SqliteConnection connection, GuardSettings settings,
        VisitorAddress visitor, string domain, string server, long now) =>
        HeldPassAsync(connection, $"ip = @ip AND domain = @domain AND {StillGood} ORDER BY expires_at DESC LIMIT 1",
            ("@ip", visitor.Key), ("@domain", domain), ("@server", server), ("@now", now), ("@on", IsOn(settings)));

    private static TimeSpan Lifetime(SignupRequest request) => request.OwnDomain ? OwnDomainPassLifetime : PassLifetime;

    // Watch only, or a test server
    private static bool NeverRefuses(GuardSettings settings, string server) =>
        settings.Mode == GuardMode.WatchOnly || !IsCounted(settings, server);

    private static int IsOn(GuardSettings settings) => settings.Mode == GuardMode.On ? 1 : 0;

    private static async Task<HeldPass?> HeldPassAsync(SqliteConnection connection, string where,
        params (string, object?)[] parameters)
    {
        await using var command = connection.Command(
            $"SELECT id, longest_until, expires_at FROM signup_guard_passes WHERE {where};", parameters);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new HeldPass(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
    }

    //
    // Alerts
    //

    private async Task AddAlertsAsync(SqliteConnection connection,
        GuardSettings settings, VisitorAddress visitor, long now, List<GuardAlert> alerts)
    {
        if (!settings.Limits.AllSet && await IsDueAsync(connection, "not_configured", Day, now))
        {
            alerts.Add(new GuardAlert("not_configured", []));
        }
        if (visitor.IsPrivate)
        {
            await NoteProblemAsync(connection, "visitor_ip_private", now);
            if (await IsDueAsync(connection, "visitor_ip_private", Day, now))
            {
                alerts.Add(new GuardAlert("visitor_ip_private", []));
            }
        }
        await AddCapAlertsAsync(connection, settings, now, alerts);
    }

    private async Task AddCapAlertsAsync(SqliteConnection connection, GuardSettings settings, long now,
        List<GuardAlert> alerts)
    {
        await CapAsync("daily_cap", settings.Limits.DailyCap);
        await CapAsync("hourly_cap", settings.Limits.HourlyCap);

        async Task CapAsync(string name, int? cap)
        {
            var rule = RuleOf(name);
            var window = rule.Window;
            if (cap is not { } max)
            {
                return;
            }
            var count = await CountAsync(connection, now, rule);
            if (count * 2 < max)
            {
                return;
            }
            var alert = name + (count >= max ? "_full" : "_half");
            if (count >= max)
            {
                await NoteProblemAsync(connection, alert, now);
            }
            if (await IsDueAsync(connection, alert, window, now))
            {
                var network = await TopAsync(connection, "network", 1, now, rule, withTrusted: true);
                alerts.Add(new GuardAlert(alert,
                [
                    ("count", $"{count}"), ("cap", $"{max}"),
                    ("region", await TopTextAsync("server", 10, rule)), ("top_network", Text(network)),
                    .. network is [var (who, n)] ? new[] { ("top_network_name", NetworkName(who)), ("top_network_count", $"{n}") } : [],
                ]));
            }
        }

        async Task<string> TopTextAsync(string column, int most, Rule rule) =>
            Text(await TopAsync(connection, column, most, now, rule, withTrusted: true));
        static string Text(List<(string Who, int Count)> top) =>
            top.Count == 0 ? "unknown" : string.Join(',', top.Select(t => $"{t.Who}:{t.Count}"));
    }

    // Whether to give this alert now, which notes that it was: at most once in the given time, across restarts
    private static async Task<bool> IsDueAsync(SqliteConnection connection, string name, TimeSpan every, long now) =>
        await connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_alerts (event, logged_at) VALUES (@event, @now)
            ON CONFLICT DO UPDATE SET logged_at = excluded.logged_at WHERE logged_at <= @before;
            """, ("@event", name), ("@now", now), ("@before", Before(now, every))) == 1;

    // Once what they say is saved: always to the log, and to each recipient without waiting for it
    private void Raise(IEnumerable<GuardAlert> alerts)
    {
        foreach (var alert in alerts)
        {
            if (alert.IsReport)
            {
                _logger.LogInformation("{Marker} {Alert}", ReportMarker, alert);
            }
            else
            {
                _logger.LogWarning("{Marker} {Alert}", AlertMarker, alert);
            }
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
    private const string CodeOptionalName = "code_optional_servers";

    private static Dictionary<string, string> Values(GuardSettings settings)
    {
        var values = settings.Limits.All.ToDictionary(l => l.Name,
            l => l.Value?.ToString(CultureInfo.InvariantCulture) ?? "");
        values[TrustedName] = string.Join('\n', settings.TrustedIps);
        values[UncountedName] = string.Join('\n', settings.UncountedServers);
        values[CodeOptionalName] = string.Join('\n', settings.CodeOptionalServers);
        values[ModeName] = settings.Mode == GuardMode.On ? "on" : "watch_only";
        return values;
    }

    private static async Task<GuardSettings> ReadSettingsAsync(SqliteConnection connection)
    {
        var values = new Dictionary<string, string>();
        await using var command = connection.Command("SELECT name, value FROM signup_guard_settings;");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return new GuardSettings(
            values.GetValueOrDefault(ModeName) == "on" ? GuardMode.On : GuardMode.WatchOnly,
            GuardLimits.From(Limit),
            Lines(TrustedName), Lines(UncountedName), Lines(CodeOptionalName));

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
            var missing = settings.Limits.All.Where(l => l.Value == null).Select(l => l.Name);
            throw new InvalidGuardInputException($"The guard needs every limit to be on. Not set: {string.Join(", ", missing)}");
        }
        return settings with
        {
            TrustedIps = settings.TrustedIps.Select(IpRanges.Normalize).Distinct().ToArray(),
            UncountedServers = settings.UncountedServers.Select(Server).Distinct().ToArray(),
            CodeOptionalServers = settings.CodeOptionalServers.Select(Server).Distinct().ToArray(),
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

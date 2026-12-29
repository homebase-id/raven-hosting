using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Homebase.SignupGuard.Chat;

/// <summary>
/// Posts the guard's alerts to a Homebase chat group, as an identity that is a member of it. An admin connects the
/// identity once and picks the group; what that gives is in the guard's own database.
/// </summary>
public sealed class ChatAlerts(string databasePath, HttpClient http, IChatSecrets secrets, TimeProvider time,
    ILogger<ChatAlerts> logger) : IGuardAlertRecipient
{
    /// <summary>
    /// What the app connecting has to be allowed: this drive, with this permission (odin-core DrivePermission: read, for who
    /// is in the group, and write), and these keys (PermissionKeys: UseTransitWrite, SendPushNotifications)
    /// </summary>
    public const string DriveAlias = ChatClient.ChatDriveAlias;
    public const string DriveType = ChatClient.ChatDriveType;
    public const int DrivePermission = 1 | 2;
    public static readonly IReadOnlyList<int> PermissionKeys = [210, 405];

    /// <summary>The alert that the connection is about to end</summary>
    public const string EndingEvent = "chat_connection_ending";

    /// <summary>How long an identity accepts an app's token (odin-core AppClientRegistration). Using it does not extend it.</summary>
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromDays(365);
    public static readonly TimeSpan EndingSoon = TimeSpan.FromDays(30);

    private static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);

    // Three tries fit in SignupGuardService.RecipientPatience
    private const int Tries = 3;
    private static readonly TimeSpan TryPatience = TimeSpan.FromSeconds(8);
    internal TimeSpan BetweenTries { get; init; } = TimeSpan.FromSeconds(2);

    private readonly GuardDatabase _database = new(databasePath);

    /// <summary>Null when no identity is connected</summary>
    public async Task<ChatStatus?> StatusAsync() => (await ReadAsync())?.Status;

    /// <summary>
    /// Posts as this identity from now on. Connecting the same one again keeps its group; another starts without one.
    /// </summary>
    public async Task ConnectAsync(ChatCredentials credentials, string by)
    {
        var now = Now;
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_chat (id, identity, secrets, connected_by, connected_at, ends_at, enabled)
            VALUES (1, @identity, @secrets, @by, @now, @ends, 0)
            ON CONFLICT DO UPDATE SET
                group_id = CASE WHEN identity = excluded.identity THEN group_id END,
                group_name = CASE WHEN identity = excluded.identity THEN group_name END,
                enabled = CASE WHEN identity = excluded.identity THEN enabled ELSE 0 END,
                last_sent_at = CASE WHEN identity = excluded.identity THEN last_sent_at END,
                last_error_at = NULL, last_error = NULL, checked_at = NULL, check_error = NULL,
                identity = excluded.identity, secrets = excluded.secrets, connected_by = excluded.connected_by,
                connected_at = excluded.connected_at, ends_at = excluded.ends_at;
            """,
            ("@identity", credentials.Identity), ("@secrets", secrets.Protect(JsonSerializer.Serialize(credentials))),
            ("@by", by), ("@now", now), ("@ends", now + (long)ConnectionLifetime.TotalMilliseconds));
    }

    /// <summary>Forgets the identity and what it was called with. Its owner removes the app there.</summary>
    public async Task DisconnectAsync()
    {
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync("DELETE FROM signup_guard_chat;");
    }

    /// <exception cref="ChatException">Why they cannot be listed</exception>
    public async Task<List<ChatGroup>> GroupsAsync(CancellationToken cancellationToken)
    {
        return await Client(await ConnectedAsync()).GroupsAsync(cancellationToken);
    }

    /// <exception cref="ChatException">The identity is not in that group</exception>
    public async Task<ChatGroup> ChooseGroupAsync(Guid id, CancellationToken cancellationToken)
    {
        var stored = await ConnectedAsync();
        var group = await Client(stored).GroupAsync(id, cancellationToken);
        await UpdateAsync(stored.Status, "group_id = @group, group_name = @name, last_error_at = NULL, last_error = NULL, check_error = NULL",
            ("@group", group.Id.ToString()), ("@name", group.Name));
        return group;
    }

    /// <exception cref="ChatException">There is no group to post to</exception>
    public async Task SetEnabledAsync(bool enabled)
    {
        var status = (await ConnectedAsync()).Status;
        if (enabled && status.GroupId == null)
        {
            throw new ChatException("Choose a chat group first.");
        }
        await UpdateAsync(status, "enabled = @enabled", ("@enabled", enabled));
    }

    /// <summary>What is not posted: names from <see cref="ChatChoices"/></summary>
    public async Task<IReadOnlySet<string>> HiddenAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command("SELECT name FROM signup_guard_chat_hidden;");
        await using var reader = await command.ExecuteReaderAsync();
        var hidden = new HashSet<string>();
        while (await reader.ReadAsync())
        {
            hidden.Add(reader.GetString(0));
        }
        return hidden;
    }

    /// <summary>Posts only these from now on: names from <see cref="ChatChoices"/></summary>
    public async Task ShowOnlyAsync(IReadOnlyCollection<string> shown)
    {
        await using var connection = await _database.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await connection.ExecuteAsync("DELETE FROM signup_guard_chat_hidden;");
        foreach (var name in ChatChoices.Names.Except(shown))
        {
            await connection.ExecuteAsync("INSERT INTO signup_guard_chat_hidden (name) VALUES (@name);", ("@name", name));
        }
        await transaction.CommitAsync();
    }

    /// <summary>Posts a message saying it is a test, whether alerts are on or not</summary>
    /// <returns>The members who cannot get it</returns>
    /// <exception cref="ChatException">Why it was not sent</exception>
    public async Task<string[]> SendTestAsync(CancellationToken cancellationToken) =>
        await PostAsync(await ConnectedAsync(), ChatAlertText.Test, cancellationToken);

    /// <summary>Posts the alert. One that cannot be sent is logged and shown to admins, never posted later.</summary>
    public Task SendAsync(GuardAlert alert, CancellationToken cancellationToken) => TrySendAsync(alert, cancellationToken);

    /// <summary>Whether it would be posted: alerts are on, and an admin did not turn this kind off</summary>
    public async Task<bool> IsWantedAsync(GuardAlert alert) =>
        await ReadAsync() is { Status.Enabled: true } && ChatChoices.Shown(alert, await HiddenAsync()) != null;

    /// <summary>
    /// Posts it if it is wanted; false when it was not posted. True when only the answer was lost, as it may be there: it was
    /// tried three times already, and trying on would post it again and again.
    /// </summary>
    public async Task<bool> TrySendAsync(GuardAlert alert, CancellationToken cancellationToken)
    {
        if (await ReadAsync() is not { Status.Enabled: true } stored ||
            ChatChoices.Shown(alert, await HiddenAsync()) is not { } shown)
        {
            return true;
        }
        try
        {
            await PostAsync(stored, ChatAlertText.For(shown), cancellationToken);
            return true;
        }
        catch (ChatException e)
        {
            LogFailure(e);
            return e.MaybePosted;
        }
    }

    /// <summary>
    /// Once a day while alerts are on, makes sure they could still be posted, so a broken connection shows before an
    /// alert is lost to it
    /// </summary>
    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (await ReadAsync() is not { Status: { Enabled: true, GroupId: { } group } status } stored ||
            Now - stored.CheckedAt < CheckEvery.TotalMilliseconds)
        {
            return;
        }
        try
        {
            await TryAsync(stored, (client, token) => client.GroupAsync(group, token), cancellationToken);
            await UpdateAsync(status, "checked_at = @now, check_error = NULL", ("@now", Now));
        }
        catch (ChatException e)
        {
            // One that may pass by itself is checked again the next hour, and logged only the first time
            if (!e.Passing || status.CheckError == null)
            {
                LogFailure(e);
            }
            await UpdateAsync(status, "checked_at = @checked, check_error = @error",
                ("@checked", e.Passing ? stored.CheckedAt : Now), ("@error", e.Message));
        }
    }

    //

    // Posts, and keeps how it went for the admin page. Returns the members who cannot get it.
    private async Task<string[]> PostAsync(Stored stored, string text, CancellationToken cancellationToken)
    {
        var status = stored.Status;
        var maybePosted = false;
        try
        {
            var groupId = status.GroupId ?? throw new ChatException("Choose a chat group first.");
            // Each try is a new message. The same one again would be refused when only the answer was lost, and also when
            // it was stored but never sent on: nothing tells those apart, and an alert twice is better than none.
            var (group, refused) = await TryAsync(stored, async (client, token) =>
            {
                var found = await client.GroupAsync(groupId, token);
                try
                {
                    return (found, await client.SendAsync(found, text, time.GetUtcNow(), token));
                }
                catch (Exception e) when (e is OperationCanceledException or ChatException { Passing: true, NotTaken: false })
                {
                    maybePosted = true;
                    throw;
                }
            }, cancellationToken);
            await NoteAsync(
                "group_name = @name, last_sent_at = @now, last_error_at = @failed, last_error = @error, check_error = NULL",
                ("@name", group.Name), ("@now", Now), ("@failed", refused.Length == 0 ? null : Now),
                ("@error", refused.Length == 0 ? null : $"The last message did not go to {string.Join(", ", refused)}."));
            return refused;
        }
        catch (ChatException e)
        {
            await NoteAsync("last_error_at = @now, last_error = @error", ("@now", Now), ("@error", e.Message));
            e.MaybePosted = maybePosted;
            throw;
        }

        // How it went, for the admin page: when that cannot be kept, the message is posted all the same
        async Task NoteAsync(string set, params (string Name, object? Value)[] values)
        {
            try
            {
                await UpdateAsync(status, set, values);
            }
            catch (SqliteException e)
            {
                logger.LogError(e, "Could not note how posting to the chat group went");
            }
        }
    }

    // Up to three times, as long as what went wrong may pass by itself
    private async Task<T> TryAsync<T>(Stored stored, Func<ChatClient, CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        var client = Client(stored);
        for (var tried = 1; ; tried++)
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(TryPatience);
            try
            {
                return await action(client, patience.Token);
            }
            catch (ChatException e) when (e.Passing && tried < Tries)
            {
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                if (tried == Tries)
                {
                    throw new ChatException($"{stored.Status.Identity} did not answer in time.", passing: true, e);
                }
            }
            await Task.Delay(BetweenTries, cancellationToken);
        }
    }

    // To the log only: posting that posting failed would go round and round
    private void LogFailure(ChatException e) =>
        logger.LogError(e, "{Marker} event=chat_failed", SignupGuardService.AlertMarker);

    private sealed record Stored(ChatStatus Status, string Secrets, long? CheckedAt);

    private async Task<Stored> ConnectedAsync() =>
        await ReadAsync() ?? throw new ChatException("No identity is connected.");

    private ChatClient Client(Stored stored)
    {
        try
        {
            return new ChatClient(http, JsonSerializer.Deserialize<ChatCredentials>(secrets.Unprotect(stored.Secrets))!);
        }
        catch (CryptographicException e)
        {
            throw new ChatException($"The connection to {stored.Status.Identity} cannot be opened any more. Connect it again.", inner: e);
        }
    }

    private async Task<Stored?> ReadAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command(
            """
            SELECT identity, connected_by, connected_at, ends_at, group_id, group_name, enabled, last_sent_at,
                last_error_at, last_error, check_error, secrets, checked_at
            FROM signup_guard_chat;
            """);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        return new Stored(
            new ChatStatus(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3),
                Text(4) is { } group ? Guid.Parse(group) : null, Text(5), reader.GetBoolean(6), Number(7), Number(8), Text(9), Text(10)),
            reader.GetString(11), Number(12));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        long? Number(int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);
    }

    // Only while it is the same connection: one replaced meanwhile is not told how the old one went
    private async Task UpdateAsync(ChatStatus status, string changes, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            $"UPDATE signup_guard_chat SET {changes} WHERE identity = @identity AND connected_at = @connected;",
            [.. parameters, ("@identity", status.Identity), ("@connected", status.ConnectedAt)]);
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();
}

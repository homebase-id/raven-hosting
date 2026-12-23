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
                last_error_at = NULL, last_error = NULL, checked_at = NULL,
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
        await UpdateAsync(stored.Status, "group_id = @group, group_name = @name, last_error_at = NULL, last_error = NULL",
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

    /// <summary>Posts a message saying it is a test, whether alerts are on or not</summary>
    /// <exception cref="ChatException">Why it was not sent</exception>
    public async Task SendTestAsync(CancellationToken cancellationToken) =>
        await PostAsync(await ConnectedAsync(), ChatAlertText.Test, cancellationToken);

    /// <summary>Posts the alert. One that cannot be sent is logged and shown to admins, never posted later.</summary>
    public async Task SendAsync(GuardAlert alert, CancellationToken cancellationToken)
    {
        if (await ReadAsync() is not { Status.Enabled: true } stored)
        {
            return;
        }
        try
        {
            await PostAsync(stored, ChatAlertText.For(alert), cancellationToken);
        }
        catch (ChatException e)
        {
            LogFailure(e);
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
        await UpdateAsync(status, "checked_at = @now", ("@now", Now));
        try
        {
            await RecordingAsync(status, () => Client(stored).GroupAsync(group, cancellationToken));
        }
        catch (ChatException e)
        {
            LogFailure(e);
        }
    }

    //

    private async Task PostAsync(Stored stored, string text, CancellationToken cancellationToken)
    {
        var status = stored.Status;
        var groupId = status.GroupId ?? throw new ChatException("Choose a chat group first.");
        // One id for every try, so one that got through without us hearing is not posted twice
        var messageId = Guid.NewGuid();
        await RecordingAsync(status, async () =>
        {
            var client = Client(stored);
            for (var tried = 1; ; tried++)
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                patience.CancelAfter(TryPatience);
                try
                {
                    var group = await client.GroupAsync(groupId, patience.Token);
                    await client.SendAsync(group, messageId, text, time.GetUtcNow(), patience.Token);
                    return group;
                }
                catch (ChatException e) when (e.Passing && tried < Tries)
                {
                }
                catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
                {
                    if (tried == Tries)
                    {
                        throw new ChatException($"{status.Identity} did not answer in time.", passing: true, e);
                    }
                }
                await Task.Delay(BetweenTries, cancellationToken);
            }
        });
        await UpdateAsync(status, "last_sent_at = @now", ("@now", Now));
    }

    // Keeps how it went, for the admin page
    private async Task RecordingAsync(ChatStatus status, Func<Task<ChatGroup>> action)
    {
        try
        {
            var group = await action();
            await UpdateAsync(status, "group_name = @name, last_error_at = NULL, last_error = NULL", ("@name", group.Name));
        }
        catch (ChatException e)
        {
            await UpdateAsync(status, "last_error_at = @now, last_error = @error", ("@now", Now), ("@error", e.Message));
            throw;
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
                last_error_at, last_error, secrets, checked_at
            FROM signup_guard_chat;
            """);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        return new Stored(
            new ChatStatus(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3),
                Text(4) is { } group ? Guid.Parse(group) : null, Text(5), reader.GetBoolean(6), Number(7), Number(8), Text(9)),
            reader.GetString(10), Number(11));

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

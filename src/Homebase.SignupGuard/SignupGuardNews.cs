using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard;

// News for the chat group: each new identity, and each plan bought. It names people, so unlike alerts it is never logged.
// Kept in the database until it is posted, so neither a restart nor a chat identity that is away for a while loses any.

/// <param name="NotedAt">When it happened</param>
public sealed record GuardNews(long Id, DateTimeOffset NotedAt, GuardAlert Alert);

public sealed partial class SignupGuardService
{
    /// <summary>
    /// How long a new identity waits to be told: a sign-up that fails is given back before that. The host may wait a minute
    /// and a half for the identity's certificate, and fail after it.
    /// </summary>
    public static readonly TimeSpan NewsDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Notes a sign-up to tell of. What is known of one identity can come in parts, from its pass and its invitation code.
    /// </summary>
    /// <param name="code">The invitation code it used, which <see cref="ForgetSignupAsync"/> goes by</param>
    public async Task NoteSignupAsync(string identity, string? code, IReadOnlyList<(string Name, string Value)> fields)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await NoteSignupAsync(connection, Domain(identity), code, null, fields);
    }

    private Task NoteSignupAsync(SqliteConnection connection, string identity, string? code, string? passId,
        IReadOnlyList<(string Name, string Value)> fields) =>
        connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_news (event, identity, code, pass_id, fields, noted_at, due_at)
                VALUES (@event, @identity, @code, @pass, @fields, @now, @due)
            ON CONFLICT (identity) WHERE event = 'new_identity'
                -- Without a code it comes from the guard, for the pass of this try
                DO UPDATE SET code = coalesce(excluded.code, code), fields = json_patch(fields, excluded.fields),
                    pass_id = CASE WHEN excluded.code IS NULL THEN excluded.pass_id ELSE pass_id END,
                    noted_at = excluded.noted_at, due_at = excluded.due_at;
            """,
            ("@event", GuardAlert.NewIdentity), ("@identity", identity), ("@code", code), ("@pass", passId),
            ("@fields", Json(fields)), ("@now", Now), ("@due", Now + (long)NewsDelay.TotalMilliseconds));

    /// <summary>The identity's sign-up with the code failed: it is not told, unless it was already</summary>
    public async Task ForgetSignupAsync(string code, string identity)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            "DELETE FROM signup_guard_news WHERE event = @event AND code = @code AND identity = @identity;",
            ("@event", GuardAlert.NewIdentity), ("@code", code), ("@identity", Domain(identity)));
    }

    /// <summary>Notes something to tell at once</summary>
    public async Task NoteNewsAsync(string name, string identity, IReadOnlyList<(string Name, string Value)> fields)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO signup_guard_news (event, identity, fields, noted_at, due_at) VALUES (@event, @identity, @fields, @now, @now);",
            ("@event", name), ("@identity", identity), ("@fields", Json(fields)), ("@now", Now));
    }

    /// <summary>The oldest news that is due; null when there is none. Given until <see cref="NewsDoneAsync"/></summary>
    public async Task<GuardNews?> NextNewsAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var command = connection.Command(
            "SELECT id, noted_at, event, identity, fields FROM signup_guard_news WHERE due_at <= @now ORDER BY id LIMIT 1;", ("@now", Now));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(4))!;
        return new GuardNews(reader.GetInt64(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
            new GuardAlert(reader.GetString(2), [("identity", reader.GetString(3)), .. fields.Select(f => (f.Key, f.Value))]));
    }

    /// <summary>Gives up on news from before then; returns how many</summary>
    public async Task<int> DropNewsAsync(DateTimeOffset before)
    {
        await using var connection = await _database.OpenAsync();
        var until = ("@before", (object?)before.ToUnixTimeMilliseconds());
        if (await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_news WHERE noted_at < @before;", until) == 0)
        {
            return 0;
        }
        using var writer = await WriterAsync(default);
        return (int)await connection.ScalarAsync(
            "DELETE FROM signup_guard_news WHERE noted_at < @before; SELECT changes();", until);
    }

    /// <summary>It was posted, or is not going to be</summary>
    public async Task NewsDoneAsync(long id)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync("DELETE FROM signup_guard_news WHERE id = @id;", ("@id", id));
    }

    private static string Json(IReadOnlyList<(string Name, string Value)> fields) =>
        JsonSerializer.Serialize(fields.ToDictionary(f => f.Name, f => f.Value));
}

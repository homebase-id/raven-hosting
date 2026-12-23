using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard;

// News for the chat group: each new identity, and each plan bought. It names people, so unlike alerts it is never logged.
// Kept in the database until its turn, so a restart loses at most the one being sent.
public sealed partial class SignupGuardService
{
    /// <summary>How long a new identity waits to be told: a sign-up that fails is given back before that</summary>
    public static readonly TimeSpan NewsDelay = TimeSpan.FromMinutes(1);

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
            INSERT INTO signup_guard_news (event, identity, code, pass_id, fields, due_at)
                VALUES (@event, @identity, @code, @pass, @fields, @due)
            ON CONFLICT (identity) WHERE event = 'new_identity'
                DO UPDATE SET code = coalesce(excluded.code, code), fields = json_patch(fields, excluded.fields);
            """,
            ("@event", GuardAlert.NewIdentity), ("@identity", identity), ("@code", code), ("@pass", passId),
            ("@fields", Json(fields)), ("@due", Now + (long)NewsDelay.TotalMilliseconds));

    /// <summary>A sign-up with the code failed: it is not told, unless it was already</summary>
    /// <param name="identity">Whose it was; null when the host does not say, which is taken to be the latest</param>
    public async Task ForgetSignupAsync(string code, string? identity)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            """
            DELETE FROM signup_guard_news WHERE id = (SELECT MAX(id) FROM signup_guard_news
                WHERE event = @event AND code = @code AND (@identity IS NULL OR identity = @identity));
            """, ("@event", GuardAlert.NewIdentity), ("@code", code), ("@identity", identity));
    }

    /// <summary>Notes something to tell at once</summary>
    public async Task NoteNewsAsync(string name, string identity, IReadOnlyList<(string Name, string Value)> fields)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO signup_guard_news (event, identity, fields, due_at) VALUES (@event, @identity, @fields, @now);",
            ("@event", name), ("@identity", identity), ("@fields", Json(fields)), ("@now", Now));
    }

    /// <summary>The oldest news that is due, which is given once; null when there is none</summary>
    public async Task<GuardAlert?> TakeNewsAsync()
    {
        await using var connection = await _database.OpenAsync();
        if (await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_news WHERE due_at <= @now;", ("@now", Now)) == 0)
        {
            return null;
        }
        using var writer = await WriterAsync(default);
        await using var command = connection.Command(
            """
            DELETE FROM signup_guard_news WHERE id = (SELECT MIN(id) FROM signup_guard_news WHERE due_at <= @now)
            RETURNING event, identity, fields;
            """, ("@now", Now));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return null;
        }
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2))!;
        return new GuardAlert(reader.GetString(0), [("identity", reader.GetString(1)), .. fields.Select(f => (f.Key, f.Value))]);
    }

    private static string Json(IReadOnlyList<(string Name, string Value)> fields) =>
        JsonSerializer.Serialize(fields.ToDictionary(f => f.Name, f => f.Value));
}

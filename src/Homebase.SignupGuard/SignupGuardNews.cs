using System.Text.Json;
using Homebase.SignupGuard.Chat;
using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard;

// News for the chat group: each new identity, and each plan bought. It names people, so unlike alerts it is never logged.
// Kept in the database until it is sent, so a restart loses none.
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
        await NoteSignupAsync(connection, Domain(identity), code, fields);
    }

    private Task NoteSignupAsync(SqliteConnection connection, string identity, string? code,
        IReadOnlyList<(string Name, string Value)> fields) =>
        connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_news (event, identity, code, fields, due_at) VALUES (@event, @identity, @code, @fields, @due)
            ON CONFLICT (identity) WHERE event = 'new_identity'
                DO UPDATE SET code = coalesce(excluded.code, code), fields = json_patch(fields, excluded.fields);
            """,
            ("@event", GuardAlert.NewIdentity), ("@identity", identity), ("@code", code), ("@fields", Json(fields)),
            ("@due", Now + (long)NewsDelay.TotalMilliseconds));

    /// <summary>The latest sign-up with the code failed: it is not told, unless it was already</summary>
    public async Task ForgetSignupAsync(string code)
    {
        using var writer = await WriterAsync(default);
        await using var connection = await _database.OpenAsync();
        await connection.ExecuteAsync(
            "DELETE FROM signup_guard_news WHERE id = (SELECT MAX(id) FROM signup_guard_news WHERE event = @event AND code = @code);",
            ("@event", GuardAlert.NewIdentity), ("@code", code));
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

    /// <summary>The news that is due, oldest first, each given once</summary>
    public async Task<IReadOnlyList<GuardAlert>> TakeNewsAsync()
    {
        var news = new List<GuardAlert>();
        await using var connection = await _database.OpenAsync();
        if (await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_news WHERE due_at <= @now;", ("@now", Now)) == 0)
        {
            return news;
        }
        using var writer = await WriterAsync(default);
        await using var command = connection.Command(
            "DELETE FROM signup_guard_news WHERE due_at <= @now RETURNING id, event, identity, fields;", ("@now", Now));
        var taken = new List<(long Id, GuardAlert Alert)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(3))!;
            taken.Add((reader.GetInt64(0), new GuardAlert(reader.GetString(1),
                [("identity", reader.GetString(2)), .. fields.Select(f => (f.Key, f.Value))])));
        }
        return [.. taken.OrderBy(t => t.Id).Select(t => t.Alert)];
    }

    private static string Json(IReadOnlyList<(string Name, string Value)> fields) =>
        JsonSerializer.Serialize(fields.ToDictionary(f => f.Name, f => f.Value));
}

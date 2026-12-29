using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>An identity whose owner showed they have a working card, by a $0 check of it or by buying a plan</summary>
/// <param name="MollieId">The <c>tr_</c> payment that showed it</param>
/// <param name="Fingerprint">Mollie's name for the card, the same each time that card is used; never its number</param>
/// <param name="TestMode">With a Mollie test key: it does not count once the key is a live one</param>
/// <param name="DisputedAt">When its payment was charged back; an admin decides whether to revoke it</param>
/// <param name="RevokedAt">When an admin took it back; it cannot be had again until they restore it</param>
public record Verification(
    long Id,
    string Identity,
    string Method,
    string MollieId,
    string? Fingerprint,
    bool TestMode,
    long VerifiedAt,
    long? DisputedAt,
    long? RevokedAt,
    string? RevokedBy);

public static class VerificationMethod
{
    public const string CardCheck = "card-check";
    public const string Purchase = "purchase";
}

/// <summary>
/// An owner's try at verifying with a card: $0 payments on a Mollie customer of its own, deleted afterwards so the
/// card is not kept, unless they asked to keep it and it verified them: then it is their saved card (SavedCards)
/// </summary>
/// <param name="SessionId">The checkout session of Mollie's new card form, if it was opened</param>
/// <param name="KeepCard">They ticked "Save this card for later"</param>
/// <param name="SubmittedAt">When they last pressed the button on Mollie's card form, as their browser told</param>
/// <param name="StuckAt">When it was noticed that Mollie made no payment after that</param>
/// <param name="MollieId">The latest payment that failed on it</param>
/// <param name="Problem">Why that failed</param>
public record CardCheck(
    long Id,
    string Identity,
    string CustomerId,
    string? SessionId,
    string Status,
    bool TestMode,
    long CreatedAt,
    bool KeepCard,
    long? SubmittedAt = null,
    long? StuckAt = null,
    string? MollieId = null,
    string? Problem = null);

public static class CardCheckStatus
{
    public const string Open = "open";
    public const string Verified = "verified";

    /// <summary>The card works, but has verified as many identities as one may</summary>
    public const string CardUsed = "card-used";
    public const string Expired = "expired";
}

/// <summary>Who is verified, the card checks, and who said "Not now", in the same SQLite file as the rest</summary>
public class VerificationStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;

    public VerificationStore(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = Sqlite.ConnectionString(databasePath);
    }

    //
    // Verifications
    //

    /// <summary>The identity's verification, revoked or not; null when it never had one</summary>
    public async Task<Verification?> ForAsync(string identity, bool testMode) =>
        (await VerificationsAsync("identity = @identity AND test_mode = @test", ("@identity", identity), ("@test", testMode)))
        .FirstOrDefault();

    /// <summary>Every verification not revoked</summary>
    public Task<List<Verification>> ActiveAsync(bool testMode) =>
        VerificationsAsync("test_mode = @test AND revoked_at IS NULL", ("@test", testMode));

    public async Task<Verification?> ByMollieIdAsync(string mollieId) =>
        (await VerificationsAsync("mollie_id = @mollie", ("@mollie", mollieId))).FirstOrDefault();

    /// <summary>How many other identities the card verified</summary>
    public async Task<long> OthersWithCardAsync(string fingerprint, string identity, bool testMode) =>
        (long)(await ScalarAsync(
            "SELECT COUNT(*) FROM identity_verifications WHERE fingerprint = @fingerprint AND identity <> @identity AND test_mode = @test;",
            ("@fingerprint", fingerprint), ("@identity", identity), ("@test", testMode)))!;

    public Task AddAsync(string identity, string method, string mollieId, string? fingerprint, bool testMode, long now) =>
        ScalarAsync(
            """
            INSERT INTO identity_verifications (identity, method, mollie_id, fingerprint, test_mode, verified_at)
            VALUES (@identity, @method, @mollie, @fingerprint, @test, @now);
            """,
            ("@identity", identity), ("@method", method), ("@mollie", mollieId), ("@fingerprint", fingerprint),
            ("@test", testMode), ("@now", now));

    public Task SetDisputedAsync(long id, long now) =>
        ScalarAsync("UPDATE identity_verifications SET disputed_at = @now WHERE id = @id;", ("@id", id), ("@now", now));

    /// <summary>Revokes it, or restores it with nulls</summary>
    public Task SetRevokedAsync(long id, long? at, string? by) =>
        ScalarAsync("UPDATE identity_verifications SET revoked_at = @at, revoked_by = @by WHERE id = @id;",
            ("@id", id), ("@at", at), ("@by", by));

    /// <summary>Forgets it, and that its owner said "Not now"</summary>
    public Task DeleteAsync(long id, string identity) =>
        ScalarAsync(
            """
            DELETE FROM identity_verifications WHERE id = @id;
            DELETE FROM verification_dismissals WHERE identity = @identity;
            """,
            ("@id", id), ("@identity", identity));

    //
    // Card checks
    //

    public async Task<CardCheck> AddCheckAsync(string identity, string customerId, bool testMode, long now) =>
        (await GetCheckAsync((long)(await ScalarAsync(
            """
            INSERT INTO card_checks (identity, customer_id, status, tries, test_mode, created_at)
            VALUES (@identity, @customer, 'open', 0, @test, @now)
            RETURNING id;
            """,
            ("@identity", identity), ("@customer", customerId), ("@test", testMode), ("@now", now)))!))!;

    public async Task<CardCheck?> GetCheckAsync(long id) =>
        (await ChecksAsync("id = @id", ("@id", id))).FirstOrDefault();

    /// <summary>The identity's latest check still open and begun after the time given</summary>
    public async Task<CardCheck?> OpenCheckAsync(string identity, bool testMode, long after) =>
        (await ChecksAsync("identity = @identity AND test_mode = @test AND status = 'open' AND created_at > @after ORDER BY id DESC LIMIT 1",
            ("@identity", identity), ("@test", testMode), ("@after", after))).FirstOrDefault();

    /// <summary>Every check still open and begun before the time given</summary>
    public Task<List<CardCheck>> OpenChecksAsync(bool testMode, long before) =>
        ChecksAsync("status = 'open' AND test_mode = @test AND created_at < @before ORDER BY id",
            ("@test", testMode), ("@before", before));

    /// <summary>Every check since then</summary>
    public Task<List<CardCheck>> ChecksSinceAsync(bool testMode, long since) =>
        ChecksAsync("test_mode = @test AND created_at >= @since ORDER BY id DESC", ("@test", testMode), ("@since", since));

    /// <summary>The identity's checks, newest first</summary>
    public Task<List<CardCheck>> ChecksOfAsync(string identity, bool testMode) =>
        ChecksAsync("identity = @identity AND test_mode = @test ORDER BY id DESC", ("@identity", identity), ("@test", testMode));

    /// <summary>A payment on it failed, and why</summary>
    public Task SetProblemAsync(long id, string mollieId, string? problem) =>
        ScalarAsync("UPDATE card_checks SET mollie_id = @mollie, problem = @problem WHERE id = @id;",
            ("@id", id), ("@mollie", mollieId), ("@problem", problem));

    /// <summary>The card form was submitted; false when the identity has no such check under way</summary>
    public async Task<bool> SetSubmittedAsync(long id, string identity, long now) =>
        await ScalarAsync("UPDATE card_checks SET submitted_at = @now WHERE id = @id AND identity = @identity AND status = 'open' RETURNING id;",
            ("@id", id), ("@identity", identity), ("@now", now)) != null;

    /// <summary>Marks a submitted one that Mollie made no payment for; false when it was marked before</summary>
    public async Task<bool> SetStuckAsync(long id, long now) =>
        await ScalarAsync("UPDATE card_checks SET stuck_at = @now WHERE id = @id AND stuck_at IS NULL RETURNING id;",
            ("@id", id), ("@now", now)) != null;

    /// <summary>
    /// Checks that are over, whose customer at Mollie is yet to be deleted; not one that verified with the card kept,
    /// even before it is marked kept
    /// </summary>
    public Task<List<CardCheck>> UncleanedChecksAsync(bool testMode) =>
        ChecksAsync("status <> 'open' AND test_mode = @test AND customer_deleted_at IS NULL AND kept_at IS NULL " +
                    "AND NOT (keep_card = 1 AND status = 'verified') ORDER BY id", ("@test", testMode));

    /// <summary>How often the identity has tried since the time given</summary>
    public async Task<long> TriesSinceAsync(string identity, long since) =>
        (long)(await ScalarAsync(
            "SELECT COALESCE(SUM(tries), 0) FROM card_checks WHERE identity = @identity AND created_at > @since;",
            ("@identity", identity), ("@since", since)))!;

    public Task AddTryAsync(long id) =>
        ScalarAsync("UPDATE card_checks SET tries = tries + 1 WHERE id = @id;", ("@id", id));

    public Task SetTriesAtLeastAsync(long id, int tries) =>
        ScalarAsync("UPDATE card_checks SET tries = MAX(tries, @tries) WHERE id = @id;", ("@id", id), ("@tries", tries));

    public Task SetSessionAsync(long id, string sessionId) =>
        ScalarAsync("UPDATE card_checks SET session_id = @session WHERE id = @id;", ("@id", id), ("@session", sessionId));

    public Task SetStatusAsync(long id, string status) =>
        ScalarAsync("UPDATE card_checks SET status = @status WHERE id = @id;", ("@id", id), ("@status", status));

    public Task SetCustomerDeletedAsync(long id, long now) =>
        ScalarAsync("UPDATE card_checks SET customer_deleted_at = @now WHERE id = @id;", ("@id", id), ("@now", now));

    /// <summary>Whether the customer is a card check's whose card was kept, as the owner's saved card</summary>
    public async Task<bool> IsKeptCustomerAsync(string customerId) =>
        (long)(await ScalarAsync(
            "SELECT COUNT(*) FROM card_checks WHERE customer_id = @customer " +
            "AND (kept_at IS NOT NULL OR (keep_card = 1 AND status = 'verified'));", ("@customer", customerId)))! > 0;

    public Task SetKeepCardAsync(long id, bool keep) =>
        ScalarAsync("UPDATE card_checks SET keep_card = @keep WHERE id = @id;", ("@id", id), ("@keep", keep));

    /// <summary>Its customer, and the card on it, became the owner's saved card: never to be deleted as a check's</summary>
    public Task SetKeptAsync(long id, long now) =>
        ScalarAsync("UPDATE card_checks SET kept_at = @now WHERE id = @id;", ("@id", id), ("@now", now));

    //
    // Not now
    //

    public Task SetDismissedAsync(string identity, long now) =>
        ScalarAsync(
            """
            INSERT INTO verification_dismissals (identity, dismissed_at) VALUES (@identity, @now)
            ON CONFLICT(identity) DO UPDATE SET dismissed_at = excluded.dismissed_at;
            """,
            ("@identity", identity), ("@now", now));

    public async Task<bool> DismissedSinceAsync(string identity, long since) =>
        await ScalarAsync("SELECT 1 FROM verification_dismissals WHERE identity = @identity AND dismissed_at > @since;",
            ("@identity", identity), ("@since", since)) != null;

    //

    private Task<List<Verification>> VerificationsAsync(string where, params (string Name, object? Value)[] parameters) =>
        ReadAsync(
            "SELECT id, identity, method, mollie_id, fingerprint, test_mode, verified_at, disputed_at, revoked_at, revoked_by " +
            $"FROM identity_verifications WHERE {where};",
            reader => new Verification(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetStringOrNull(4), reader.GetBoolean(5), reader.GetInt64(6), reader.GetInt64OrNull(7), reader.GetInt64OrNull(8),
                reader.GetStringOrNull(9)),
            parameters);

    private Task<List<CardCheck>> ChecksAsync(string where, params (string Name, object? Value)[] parameters) =>
        ReadAsync(
            "SELECT id, identity, customer_id, session_id, status, test_mode, created_at, keep_card, submitted_at, stuck_at, mollie_id, problem " +
            $"FROM card_checks WHERE {where};",
            reader => new CardCheck(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetStringOrNull(3),
                reader.GetString(4), reader.GetBoolean(5), reader.GetInt64(6), reader.GetBoolean(7), reader.GetInt64OrNull(8),
                reader.GetInt64OrNull(9), reader.GetStringOrNull(10), reader.GetStringOrNull(11)),
            parameters);



    private async Task<List<T>> ReadAsync<T>(string sql, Func<SqliteDataReader, T> read,
        (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = Command(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<T>();
        while (await reader.ReadAsync())
        {
            list.Add(read(reader));
        }
        return list;
    }

    // Runs it; the first column of its first row, or null when it has none
    private async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteScalarAsync();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        if (!_initialized)
        {
            await _initializeLock.WaitAsync();
            try
            {
                if (!_initialized)
                {
                    var directory = Path.GetDirectoryName(_databasePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    await using var setup = new SqliteConnection(_connectionString);
                    await setup.OpenAsync();
                    await using var command = setup.CreateCommand();
                    command.CommandText =
                        """
                        PRAGMA journal_mode=WAL;
                        CREATE TABLE IF NOT EXISTS identity_verifications (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            identity TEXT NOT NULL,
                            method TEXT NOT NULL,
                            mollie_id TEXT NOT NULL,
                            fingerprint TEXT NULL,
                            test_mode INTEGER NOT NULL,
                            verified_at INTEGER NOT NULL,
                            disputed_at INTEGER NULL,
                            revoked_at INTEGER NULL,
                            revoked_by TEXT NULL,
                            UNIQUE (identity, test_mode)
                        );
                        CREATE INDEX IF NOT EXISTS ix_identity_verifications_fingerprint ON identity_verifications(fingerprint);
                        CREATE INDEX IF NOT EXISTS ix_identity_verifications_mollie ON identity_verifications(mollie_id);
                        CREATE TABLE IF NOT EXISTS card_checks (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            identity TEXT NOT NULL,
                            customer_id TEXT NOT NULL,
                            session_id TEXT NULL,
                            status TEXT NOT NULL,
                            tries INTEGER NOT NULL,
                            test_mode INTEGER NOT NULL,
                            created_at INTEGER NOT NULL,
                            customer_deleted_at INTEGER NULL,
                            keep_card INTEGER NOT NULL DEFAULT 0,
                            kept_at INTEGER NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_card_checks_identity ON card_checks(identity);
                        CREATE TABLE IF NOT EXISTS verification_dismissals (
                            identity TEXT PRIMARY KEY,
                            dismissed_at INTEGER NOT NULL
                        );
                        """;
                    await command.ExecuteNonQueryAsync();

                    // Databases from before saved cards
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "keep_card", "INTEGER NOT NULL DEFAULT 0");
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "kept_at", "INTEGER NULL");
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "submitted_at", "INTEGER NULL");
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "stuck_at", "INTEGER NULL");
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "mollie_id", "TEXT NULL");
                    await Sqlite.AddColumnIfMissingAsync(setup, "card_checks", "problem", "TEXT NULL");
                    _initialized = true;
                }
            }
            finally
            {
                _initializeLock.Release();
            }
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}

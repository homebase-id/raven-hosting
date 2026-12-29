using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard;

/// <summary>The guard's SQLite file, and the numbered changes that bring it up to date the first time it is opened</summary>
internal sealed class GuardDatabase
{
    /// <summary>
    /// Every change ever made to the tables or their data, in order. Each runs once, in one transaction with the note
    /// that it ran. Never edit or remove one that has shipped: add another.
    /// </summary>
    internal static readonly IReadOnlyList<string> Migrations =
    [
        """
        CREATE TABLE signup_guard_settings (
            name TEXT NOT NULL PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE signup_guard_setting_changes (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            changed_at INTEGER NOT NULL,
            changed_by TEXT NOT NULL,
            setting TEXT NOT NULL,
            old_value TEXT NOT NULL,
            new_value TEXT NOT NULL
        );
        CREATE TABLE signup_guard_passes (
            id TEXT NOT NULL PRIMARY KEY,
            domain TEXT NOT NULL,
            server TEXT NOT NULL,
            given_at INTEGER NOT NULL,
            expires_at INTEGER NOT NULL,
            longest_until INTEGER NOT NULL,
            used_at INTEGER NULL,
            ip TEXT NOT NULL,
            subnet TEXT NOT NULL,
            network INTEGER NULL,
            trusted INTEGER NOT NULL,
            counted INTEGER NOT NULL,
            used_counted INTEGER NULL,
            used_on INTEGER NULL,
            over_limit TEXT NULL,
            cookie_id TEXT NULL,
            email TEXT NULL,
            invitation_code TEXT NULL
        );
        CREATE INDEX ix_signup_guard_passes_given ON signup_guard_passes(given_at);
        CREATE INDEX ix_signup_guard_passes_ip ON signup_guard_passes(ip, given_at);
        CREATE INDEX ix_signup_guard_passes_subnet ON signup_guard_passes(subnet, given_at);
        CREATE INDEX ix_signup_guard_passes_network ON signup_guard_passes(network, given_at);
        CREATE TABLE signup_guard_refusals (
            hour INTEGER NOT NULL,
            over_limit TEXT NOT NULL,
            ip TEXT NOT NULL,
            server TEXT NOT NULL,
            times INTEGER NOT NULL,
            PRIMARY KEY (hour, over_limit, ip, server)
        );
        CREATE TABLE signup_guard_alerts (
            event TEXT NOT NULL PRIMARY KEY,
            logged_at INTEGER NOT NULL
        );
        """,
        // The identity alerts are posted to a chat group as: one row, or none
        """
        CREATE TABLE signup_guard_chat (
            id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
            identity TEXT NOT NULL,
            secrets TEXT NOT NULL,
            connected_by TEXT NOT NULL,
            connected_at INTEGER NOT NULL,
            ends_at INTEGER NOT NULL,
            group_id TEXT NULL,
            group_name TEXT NULL,
            enabled INTEGER NOT NULL,
            last_sent_at INTEGER NULL,
            last_error_at INTEGER NULL,
            last_error TEXT NULL,
            checked_at INTEGER NULL,
            check_error TEXT NULL
        );
        """,
        // For the reports: the identities made, and what stays of them once they are deleted
        """
        CREATE TABLE signup_guard_identities (
            domain TEXT NOT NULL PRIMARY KEY,
            server TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            pass_id TEXT NULL
        );
        CREATE INDEX ix_signup_guard_identities_created ON signup_guard_identities(created_at);
        INSERT INTO signup_guard_identities (domain, server, created_at, pass_id)
            SELECT domain, server, MAX(used_at), id FROM signup_guard_passes
            WHERE used_at IS NOT NULL AND used_counted = 1 GROUP BY domain;
        CREATE TABLE signup_guard_problems (
            day INTEGER NOT NULL,
            name TEXT NOT NULL,
            PRIMARY KEY (day, name)
        );
        CREATE TABLE signup_guard_totals (
            name TEXT NOT NULL PRIMARY KEY,
            value INTEGER NOT NULL
        );
        """,
        // Limits an admin reset, which count from then on, and passes cleared by address
        """
        CREATE TABLE signup_guard_resets (
            name TEXT NOT NULL PRIMARY KEY,
            reset_at INTEGER NOT NULL
        );
        ALTER TABLE signup_guard_passes ADD COLUMN cleared INTEGER NOT NULL DEFAULT 0;
        """,
        // News on its way to the chat group, and what an admin chose not to have posted there
        """
        CREATE TABLE signup_guard_news (
            id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            event TEXT NOT NULL,
            identity TEXT NOT NULL,
            code TEXT NULL,
            pass_id TEXT NULL,
            fields TEXT NOT NULL,
            noted_at INTEGER NOT NULL,
            due_at INTEGER NOT NULL
        );
        CREATE UNIQUE INDEX ix_signup_guard_news_new_identity ON signup_guard_news(identity) WHERE event = 'new_identity';
        CREATE TABLE signup_guard_chat_hidden (
            name TEXT NOT NULL PRIMARY KEY
        );
        """,
    ];

    private readonly string _path;
    private readonly string _connectionString;
    private readonly IReadOnlyList<string> _migrations;
    private readonly SemaphoreSlim _migrateLock = new(1, 1);
    private volatile bool _migrated;

    public GuardDatabase(string path, IReadOnlyList<string>? migrations = null)
    {
        _path = path;
        _migrations = migrations ?? Migrations;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        await MigrateAsync(cancellationToken);
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task MigrateAsync(CancellationToken cancellationToken)
    {
        if (_migrated)
        {
            return;
        }

        await _migrateLock.WaitAsync(cancellationToken);
        try
        {
            if (_migrated)
            {
                return;
            }

            if (Path.GetDirectoryName(_path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(
                """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS signup_guard_migrations (
                    number INTEGER NOT NULL PRIMARY KEY,
                    applied_at INTEGER NOT NULL
                );
                """);

            for (var number = 1; number <= _migrations.Count; number++)
            {
                // Takes the write lock at once, so another process starting now waits here and then finds it done
                await using var transaction = connection.BeginTransaction();
                var done = await connection.ScalarAsync(
                    "SELECT COUNT(*) FROM signup_guard_migrations WHERE number = @number;", ("@number", number));
                if (done == 0)
                {
                    await connection.ExecuteAsync(_migrations[number - 1]);
                    await connection.ExecuteAsync(
                        "INSERT INTO signup_guard_migrations (number, applied_at) VALUES (@number, @now);",
                        ("@number", number), ("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                }
                await transaction.CommitAsync(cancellationToken);
            }
            _migrated = true;
        }
        finally
        {
            _migrateLock.Release();
        }
    }
}

internal static class SqliteCommands
{
    public static SqliteCommand Command(this SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return command;
    }

    public static async Task<int> ExecuteAsync(this SqliteConnection connection,
        string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    /// <summary>A number; 0 for null or no row</summary>
    public static async Task<long> ScalarAsync(this SqliteConnection connection,
        string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(sql, parameters);
        return await command.ExecuteScalarAsync() is long value ? value : 0;
    }
}

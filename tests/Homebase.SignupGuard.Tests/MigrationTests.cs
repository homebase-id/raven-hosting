using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard.Tests;

public class MigrationTests : GuardTestBase
{
    private const string Later = "ALTER TABLE signup_guard_passes ADD COLUMN extra TEXT NULL; " +
                                 "UPDATE signup_guard_passes SET extra = 'filled in';";

    private async Task<long> Count(IReadOnlyList<string> migrations, string sql)
    {
        await using var connection = await new GuardDatabase(Path, migrations).OpenAsync();
        return await connection.ScalarAsync(sql);
    }

    [Test]
    public async Task AnOldDatabaseIsBroughtUpToDateWithItsDataKept()
    {
        await Request("20.0.0.1");
        var filled = await Count([.. GuardDatabase.Migrations, Later],
            "SELECT COUNT(*) FROM signup_guard_passes WHERE extra = 'filled in';");
        Assert.That(filled, Is.EqualTo(1));
        await Request("20.0.0.2");
        Assert.That(await Count([.. GuardDatabase.Migrations, Later],
            "SELECT COUNT(*) FROM signup_guard_passes WHERE extra = 'filled in';"), Is.EqualTo(1), "it ran once");
    }

    [Test]
    public async Task IdentitiesMadeBeforeTheReportsAreInThem()
    {
        await Count([.. GuardDatabase.Migrations.Take(2),
            """
            INSERT INTO signup_guard_passes (id, domain, server, given_at, expires_at, longest_until, ip, subnet, trusted, counted, used_at, used_counted)
            VALUES ('a', 'sam.example', 'eu', 1, 1, 1, 'ip', 'subnet', 0, 1, 5, 1), ('b', 'sam.example', 'eu', 1, 1, 1, 'ip', 'subnet', 0, 1, 7, 1),
                   ('c', 'test.example', 'eu', 1, 1, 1, 'ip', 'subnet', 0, 0, 5, 0), ('d', 'never.example', 'eu', 1, 1, 1, 'ip', 'subnet', 0, 1, NULL, NULL);
            """], "SELECT 1;");
        await using var connection = new SqliteConnection($"Data Source={Path}");
        await connection.OpenAsync();
        await connection.ExecuteAsync(GuardDatabase.Migrations[2]);
        Assert.That(await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_identities;"), Is.EqualTo(1));
        Assert.That(await connection.ScalarAsync("SELECT created_at FROM signup_guard_identities WHERE domain = 'sam.example';"), Is.EqualTo(7));
    }

    [Test]
    public async Task AChangeThatFailsHalfwayLeavesNothingAndRunsAgain()
    {
        await Request("20.0.0.1");
        Assert.ThrowsAsync<SqliteException>(() =>
            Count([.. GuardDatabase.Migrations, Later + " SELECT * FROM no_such_table;"], "SELECT 1;"));
        Assert.That(await Count(GuardDatabase.Migrations,
            "SELECT COUNT(*) FROM pragma_table_info('signup_guard_passes') WHERE name = 'extra';"), Is.Zero);
        Assert.That(await Count([.. GuardDatabase.Migrations, Later], "SELECT COUNT(*) FROM signup_guard_migrations;"),
            Is.EqualTo(GuardDatabase.Migrations.Count + 1));
    }

    [Test]
    public async Task StartingTwiceAtOnceRunsEachChangeOnce()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            Count([.. GuardDatabase.Migrations, Later], "SELECT 1;"))));
        Assert.That(await Count(GuardDatabase.Migrations, "SELECT COUNT(*) FROM signup_guard_migrations;"),
            Is.EqualTo(GuardDatabase.Migrations.Count + 1));
    }
}

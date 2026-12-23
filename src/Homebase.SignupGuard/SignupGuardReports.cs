using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Homebase.SignupGuard;

// How it is going: a summary each day and each week, and milestones. They go where alerts go, with a log marker of their own.
public sealed partial class SignupGuardService
{
    /// <summary>Starts the log line of a report, which nobody has to act on</summary>
    public const string ReportMarker = "SIGNUP_GUARD_REPORT";

    /// <summary>When a day's summary is sent, the day after, in UTC: morning in America, afternoon in Europe</summary>
    public static readonly TimeSpan ReportTime = TimeSpan.FromHours(13);

    private const string TotalName = "identities_deleted";
    private const string MilestoneName = "milestone";

    /// <summary>
    /// Sends the reports that are due. Called every hour; each is sent once, and one missed while the service was down is
    /// sent when it is back.
    /// </summary>
    /// <param name="problems">What the caller knows to be wrong, by name, for the day's summary</param>
    public async Task ReportAsync(IReadOnlyList<string> problems)
    {
        var now = _time.GetUtcNow();
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var reports = new List<GuardAlert>();

        using (await WriterAsync(default))
        await using (var connection = await _database.OpenAsync())
        await using (var transaction = connection.BeginTransaction())
        {
            // Someone told to come back does not ask for a pass, so a cap that stays full is not noticed by sign-ups
            await AddCapAlertsAsync(connection, await ReadSettingsAsync(connection), Now, reports);
            if (now >= today + ReportTime && await IsDueAsync(connection, GuardAlert.DailySummary, now - today, Now))
            {
                reports.Add(await DailyAsync(connection, today, problems));
            }
            if (now >= monday + ReportTime)
            {
                // The first is of a whole week: a new guard has seen only part of the last one
                var isFirst = await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_alerts WHERE event = @event;",
                    ("@event", GuardAlert.WeeklySummary)) == 0;
                if (await IsDueAsync(connection, GuardAlert.WeeklySummary, now - monday, Now) && !isFirst)
                {
                    reports.Add(await WeeklyAsync(connection, monday));
                }
            }
            if (await MilestoneAsync(connection) is { } milestone)
            {
                reports.Add(milestone);
            }
            await transaction.CommitAsync();
        }
        Raise(reports);
    }

    private async Task<GuardAlert> DailyAsync(SqliteConnection connection, DateTimeOffset today, IReadOnlyList<string> problems)
    {
        var settings = await ReadSettingsAsync(connection);
        var all = new List<string>(problems);
        if (!settings.Limits.AllSet)
        {
            all.Add("limits_not_set");
        }
        var yesterday = today.AddDays(-1);
        await using (var command = connection.Command("SELECT name FROM signup_guard_problems WHERE day = @day ORDER BY name;",
            ("@day", yesterday.ToUnixTimeMilliseconds())))
        {
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                all.Add(reader.GetString(0));
            }
        }
        return new GuardAlert(GuardAlert.DailySummary,
        [
            ("status", all.Count == 0 ? "ok" : "check"), ("problems", all.Count == 0 ? "none" : string.Join(',', all)),
            ("mode", settings.Mode == GuardMode.On ? "on" : "watch_only"),
            ("new", await NewAsync(connection, settings, yesterday, today)),
            ("before", await NewAsync(connection, settings, yesterday.AddDays(-1), yesterday)),
            ("region", await RegionsAsync(connection, settings, yesterday, today)),
            ("over_limit", await OverAsync(connection, yesterday, today)),
        ]);
    }

    private static async Task<GuardAlert> WeeklyAsync(SqliteConnection connection, DateTimeOffset monday)
    {
        var settings = await ReadSettingsAsync(connection);
        var from = monday.AddDays(-7);
        var busiest = (Day: "none", New: 0L);
        for (var day = from; day < monday; day = day.AddDays(1))
        {
            var count = long.Parse(await NewAsync(connection, settings, day, day.AddDays(1)), CultureInfo.InvariantCulture);
            if (count > busiest.New)
            {
                busiest = ($"{day:yyyy-MM-dd}", count);
            }
        }
        return new GuardAlert(GuardAlert.WeeklySummary,
        [
            ("new", await NewAsync(connection, settings, from, monday)), ("before", await NewAsync(connection, settings, from.AddDays(-7), from)),
            ("region", await RegionsAsync(connection, settings, from, monday)), ("busiest_day", busiest.Day),
            ("busiest_day_new", $"{busiest.New}"), ("over_limit", await OverAsync(connection, from, monday)),
        ]);
    }

    // The highest one passed since the last. Looked at every hour, not at each sign-up, which may still be undone.
    private static async Task<GuardAlert?> MilestoneAsync(SqliteConnection connection)
    {
        var total = await connection.ScalarAsync(
            $"""
            SELECT (SELECT COUNT(*) FROM signup_guard_identities WHERE {NotATestServer}) +
                   coalesce((SELECT value FROM signup_guard_totals WHERE name = @name), 0);
            """, ("@name", TotalName), TestServers(await ReadSettingsAsync(connection)));
        var reached = Milestones().TakeWhile(m => m <= total).LastOrDefault();
        var isNew = reached > 0 && await connection.ExecuteAsync(
            """
            INSERT INTO signup_guard_totals (name, value) VALUES (@name, @reached)
            ON CONFLICT DO UPDATE SET value = excluded.value WHERE value < excluded.value;
            """, ("@name", MilestoneName), ("@reached", reached)) == 1;
        return isNew ? new GuardAlert(GuardAlert.Milestone, [("reached", $"{reached}"), ("total", $"{total}")]) : null;
    }

    // 10, 25, 50, 100, 250, 500, 1000, ...
    private static IEnumerable<long> Milestones()
    {
        for (var ten = 10L; ten < 1_000_000_000; ten *= 10)
        {
            yield return ten;
            yield return ten * 5 / 2;
            yield return ten * 5;
        }
    }

    private static async Task<string> NewAsync(SqliteConnection connection, GuardSettings settings,
        DateTimeOffset from, DateTimeOffset to) =>
        $"{await connection.ScalarAsync("SELECT COUNT(*) FROM signup_guard_identities WHERE created_at >= @from AND created_at < @to AND " + NotATestServer,
            [.. Window(from, to), TestServers(settings)])}";

    // Refused, and in Watch only those that would have been
    private static async Task<string> OverAsync(SqliteConnection connection, DateTimeOffset from, DateTimeOffset to) =>
        $"{await connection.ScalarAsync(
            """
            SELECT coalesce((SELECT SUM(times) FROM signup_guard_refusals WHERE hour >= @from AND hour < @to), 0) +
                   (SELECT COUNT(*) FROM signup_guard_passes WHERE counted = 1 AND over_limit IS NOT NULL
                       AND given_at >= @from AND given_at < @to);
            """, Window(from, to))}";

    private static async Task<string> RegionsAsync(SqliteConnection connection, GuardSettings settings,
        DateTimeOffset from, DateTimeOffset to)
    {
        await using var command = connection.Command(
            $"""
            SELECT server, COUNT(*) AS n FROM signup_guard_identities
            WHERE created_at >= @from AND created_at < @to AND {NotATestServer}
            GROUP BY server ORDER BY n DESC, server LIMIT 10;
            """, [.. Window(from, to), TestServers(settings)]);
        await using var reader = await command.ExecuteReaderAsync();
        var regions = new List<string>();
        while (await reader.ReadAsync())
        {
            regions.Add($"{reader.GetString(0)}:{reader.GetInt64(1)}");
        }
        return regions.Count == 0 ? "none" : string.Join(',', regions);
    }

    // By the list as it is now: a server put on it later takes what it made with it
    private const string NotATestServer = "server NOT IN (SELECT value FROM json_each(@testServers))";

    private static (string, object?) TestServers(GuardSettings settings) =>
        ("@testServers", JsonSerializer.Serialize(settings.UncountedServers));

    // For the day's summary, each time it is seen: alerts are held back for a day, and forgotten when settings change
    private static Task NoteProblemAsync(SqliteConnection connection, string name, long now) =>
        connection.ExecuteAsync("INSERT OR IGNORE INTO signup_guard_problems (day, name) VALUES (@day, @name);",
            ("@day", now - now % (long)Day.TotalMilliseconds), ("@name", name));

    private static (string, object?)[] Window(DateTimeOffset from, DateTimeOffset to) =>
        [("@from", from.ToUnixTimeMilliseconds()), ("@to", to.ToUnixTimeMilliseconds())];
}

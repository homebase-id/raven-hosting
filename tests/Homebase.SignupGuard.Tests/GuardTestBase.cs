using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Homebase.SignupGuard.Tests;

/// <summary>A guard on a real database file of its own, with a clock and a log the test holds</summary>
public abstract class GuardTestBase
{
    protected const string Eu = "createme.eu.example";
    protected const string Na = "createme.na.example";

    /// <summary>Limits no test meets by accident; each lowers the one it is about</summary>
    protected static readonly GuardLimits High = new(1000, 1000, 1000, 1000, 1000, 1000);

    protected sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 23, 30, 0, TimeSpan.Zero);

        /// <summary>How far it moves each time it is read</summary>
        public TimeSpan Step { get; set; }

        public override DateTimeOffset GetUtcNow() => Now += Step;
    }

    protected sealed class LogLines : ILogger<SignupGuardService>
    {
        public List<string> Lines { get; } = [];

        public List<string> Copy()
        {
            lock (Lines)
            {
                return [.. Lines];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }

    protected string Path { get; private set; } = "";
    protected Clock Time { get; private set; } = null!;
    protected LogLines Logged { get; private set; } = null!;
    protected SignupGuardService Guard { get; private set; } = null!;

    [SetUp]
    public void SetUpGuard()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"signup-guard-{Guid.NewGuid()}.db");
        Time = new Clock();
        Logged = new LogLines();
        Guard = NewGuard();
    }

    [TearDown]
    public void DeleteDatabase()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { Path, Path + "-wal", Path + "-shm" })
        {
            File.Delete(file);
        }
    }

    /// <summary>Another guard on the same file, as after a restart</summary>
    protected SignupGuardService NewGuard(params IGuardAlertRecipient[] recipients) => new(Path, Time, Logged, recipients);

    protected Task Set(GuardLimits limits, GuardMode mode = GuardMode.On, string[]? trusted = null,
        string[]? uncounted = null) =>
        Guard.ChangeSettingsAsync(_ => new GuardSettings(mode, limits, trusted ?? [], uncounted ?? [], []), "frodo.example");

    protected Task<GuardResult> Request(string ip, string domain = "sam.example", string server = Eu, string? passId = null,
        bool ownDomain = false) =>
        Guard.RequestAsync(new SignupRequest(domain, ip, server, ownDomain, passId));

    private int _names;

    /// <summary>Asks this many times, each for a new name from the next address given, and says how many got a pass</summary>
    protected async Task<int> Given(int times, Func<int, string> ip, string server = Eu)
    {
        var given = 0;
        for (var i = 0; i < times; i++)
        {
            given += (await Request(ip(i), $"name{_names++}.example", server)).Answer == GuardAnswer.Pass ? 1 : 0;
        }
        return given;
    }

    /// <summary>Addresses in as many different subnets</summary>
    protected static string Scattered(int i) => $"20.{i / 250}.{i % 250}.7";
}

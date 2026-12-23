using System.IO.Compression;
using System.Net;
using System.Text;
using Homebase.SignupGuard;
using Homebase.SignupGuard.Chat;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Raven.Hosting.Tests;

/// <summary>The sign-up guard's upkeep, with a network list from a source of its own</summary>
public class SignupGuardWorkerTests
{
    private string _folder = "";

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("signup-guard-worker-").FullName;

    [TearDown]
    public void TearDown()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    [TestCase(10, false)]
    [TestCase(100, true)]
    public async Task AListIsAsOldAsItsSourceSaysNotAsOurCopy(int days, bool alerts)
    {
        var made = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var time = new Clock(made.AddDays(days));
        var logged = new Lines();
        var database = Path.Combine(_folder, "signup-guard.db");
        var guard = new SignupGuardService(database, time, logged, []);
        using var source = new Source(made);
        var chat = new ChatAlerts(database, new HttpClient(source, disposeHandler: false), new NoSecrets(), time,
            NullLogger<ChatAlerts>.Instance);
        var options = new NetworkListOptions(Path.Combine(_folder, "networks.tsv.gz"), new Uri("https://networks.example/list.gz"));
        using var worker = new SignupGuardWorker(guard, chat, options, source, time, NullLogger<SignupGuardWorker>.Instance);

        await worker.StartAsync(default);
        // The chat check comes after the list; with no identity connected it does nothing, so wait for the list's date
        Assert.That(() => File.Exists(options.Path) && !File.Exists(options.Path + ".new"), Is.True.After(20_000, 50));
        if (alerts)
        {
            Assert.That(() => logged.Has("network_list_stale"), Is.True.After(5_000, 50));
        }
        await worker.StopAsync(default);

        Assert.That(File.GetLastWriteTimeUtc(options.Path), Is.EqualTo(made.UtcDateTime));
        Assert.That(logged.Has("network_list_stale"), Is.EqualTo(alerts));
        Assert.That(source.Calls, Is.EqualTo(1));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Source(DateTimeOffset made) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            using var packed = new MemoryStream();
            using (var writer = new StreamWriter(new GZipStream(packed, CompressionMode.Compress), Encoding.ASCII))
            {
                for (var i = 0; i < 110_000; i++)
                {
                    var subnet = $"{20 + i / 65536}.{i / 256 % 256}.{i % 256}";
                    writer.Write($"{subnet}.0\t{subnet}.255\t{64500 + i % 10}\tZZ\tEXAMPLE\n");
                }
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(packed.ToArray()) };
            response.Content.Headers.LastModified = made;
            return Task.FromResult(response);
        }
    }

    private sealed class NoSecrets : IChatSecrets
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string cipher) => cipher;
    }

    private sealed class Lines : ILogger<SignupGuardService>
    {
        private readonly List<string> _lines = [];

        public bool Has(string text)
        {
            lock (_lines)
            {
                return _lines.Any(l => l.Contains(text));
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add(formatter(state, exception));
            }
        }
    }
}

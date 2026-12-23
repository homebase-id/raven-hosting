using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Homebase.SignupGuard;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Raven.Hosting.Tests;

/// <summary>What the log and the chat group say of a card payment that goes wrong, against a stand-in for Mollie</summary>
public class PaymentLogTests
{
    private const string Sam = "sam.example";

    /// <summary>One customer with an open session, and one failed payment on it when <see cref="Declined"/></summary>
    private sealed class FakeMollie : HttpMessageHandler
    {
        public bool Declined { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var payment = """
                {"id":"tr_1","status":"failed","customerId":"cst_1","amount":{"currency":"USD","value":"50.00"},"metadata":{"payment":1},
                "details":{"failureReason":"insufficient_funds","failureMessage":"Not enough money"} }
                """;
            var body = path.EndsWith("/payments") ? $$"""{"_embedded":{"payments":[{{(Declined ? payment : "")}}]} }"""
                : path.Contains("/sessions") ? """{"id":"sess_1","status":"open","clientAccessToken":"token","customerId":"cst_1"}"""
                : """{"id":"cst_1"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> All { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            All.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }

    private InvitationCodeServer _inner = null!;
    private WebApplicationFactory<Program> _server = null!;
    private FakeMollie _mollie = null!;
    private Lines _log = null!;

    [SetUp]
    public void SetUp()
    {
        _inner = new InvitationCodeServer();
        _mollie = new FakeMollie();
        _log = new Lines();
        _server = _inner.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RavenHosting:Mollie:ApiKey", "test_key");
            builder.UseSetting("RavenHosting:Mollie:ProfileId", "pfl_test");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(_log);
                services.AddHttpClient(MollieClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _mollie);
                // The test does their work itself
                foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                             (s.ImplementationType == typeof(ChatNewsWorker) || s.ImplementationType == typeof(PlanGrantWorker))).ToList())
                {
                    services.Remove(worker);
                }
            });
        });
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        _inner.Dispose();
        _mollie.Dispose();
        _log.Dispose();
    }

    private T Get<T>() where T : notnull => _server.Services.GetRequiredService<T>();

    private async Task BuyAsync()
    {
        var plan = (await Get<PlanStore>().GetAsync("veterans"))!;
        await Get<PaymentService>().StartSessionAsync(Sam, plan, plan.Prices.Single(p => p.Months == 12), null, id => $"https://x/{id}");
        Assert.That(await Get<PaymentStore>().SetSubmittedAsync(Sam, PaymentKind.Purchase, _inner.Time.GetUtcNow().ToUnixTimeMilliseconds()), Is.EqualTo(1));
    }

    private async Task WorkAsync(int minutes)
    {
        _inner.Time.Offset += TimeSpan.FromMinutes(minutes);
        await Get<PaymentService>().SettleOpenAsync();
        await Get<VerificationService>().SettleOpenAsync();
    }

    private async Task<string[]> NewsAsync()
    {
        var news = new List<string>();
        while (await Get<SignupGuardService>().NextNewsAsync() is { } next)
        {
            news.Add(next.Alert.ToString());
            await Get<SignupGuardService>().NewsDoneAsync(next.Id);
        }
        return [.. news];
    }

    private string[] Logged(string part) => [.. _log.All.Where(l => l.Contains(part))];

    [Test]
    public async Task ACardFormSentThatMollieMakesNoPaymentForIsToldOnce()
    {
        await BuyAsync();
        await WorkAsync(1);
        Assert.That(Logged("got nowhere"), Is.Empty, "it may still come");
        await WorkAsync(2);
        await WorkAsync(1);
        Assert.That(Logged("got nowhere").Single(), Does.StartWith("Error: Payment 1 (checkout session sess_1, open, customer cst_1)").And.Contain("$50 / year"));
        Assert.That((await NewsAsync()).Single(), Does.StartWith("event=payment_stuck identity=sam.example what="));

        // Sent again, and again nothing
        await Get<PaymentStore>().SetSubmittedAsync(Sam, PaymentKind.Purchase, _inner.Time.GetUtcNow().ToUnixTimeMilliseconds());
        await WorkAsync(3);
        Assert.That(await NewsAsync(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task ACardCheckThatGetsNowhereIsToldToo()
    {
        await Get<VerificationService>().StartSessionAsync(Sam, false, id => $"https://x/{id}");
        Assert.That(Logged("Card check 1 (checkout session sess_1, customer cst_1) started"), Has.Length.EqualTo(1));
        await WorkAsync(5);
        Assert.That(await NewsAsync(), Is.Empty, "only looked at");

        _inner.Time.Offset += TimeSpan.FromMinutes(30);
        Assert.That(await Get<VerificationService>().SubmittedAsync(Sam), Is.EqualTo(1));
        await WorkAsync(3);
        Assert.That(Logged("Error: Card check 1"), Has.Length.EqualTo(1));
        Assert.That(await NewsAsync(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task WhyACardWasDeclinedIsLoggedOnce()
    {
        _mollie.Declined = true;
        await BuyAsync();
        await Get<VerificationService>().StartSessionAsync(Sam, false, id => $"https://x/{id}");
        await WorkAsync(3);
        await WorkAsync(1);
        Assert.That(Logged("insufficient_funds (Not enough money)"), Has.Length.EqualTo(2), "the payment, and the card check");
        Assert.That(await NewsAsync(), Is.Empty, "it did not get nowhere");
    }
}

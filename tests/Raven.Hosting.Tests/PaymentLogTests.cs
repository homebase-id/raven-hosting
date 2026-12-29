using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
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
        /// <summary>The Id a customer made now gets</summary>
        public string Customer { get; set; } = "cst_1";

        /// <summary>Whose payments fail; the others have none</summary>
        public string DeclinedCustomer { get; set; } = "cst_1";
        public string PaymentId { get; set; } = "tr_1";
        public string Status { get; set; } = "failed";
        public string Details { get; set; } = """{"failureReason":"insufficient_funds","failureMessage":"Not enough money"}""";

        /// <summary>What it was for, in dollars</summary>
        public string Amount { get; set; } = "50.00";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var payment = $$$"""
                {"id":"{{{PaymentId}}}","status":"{{{Status}}}","customerId":"{{{DeclinedCustomer}}}","amount":{"currency":"USD","value":"{{{Amount}}}"},"metadata":{"payment":1},
                "details":{{{Details}}} }
                """;
            var body = path.EndsWith("/payments") && request.Method == HttpMethod.Post ? payment
                : path.EndsWith("/payments") ? $$"""{"_embedded":{"payments":[{{(Declined && path.Contains($"/{DeclinedCustomer}/") ? payment : "")}}]} }"""
                : path.EndsWith("/mandates") ? """{"_embedded":{"mandates":[]} }"""
                : path.Contains("/sessions") ? """{"id":"sess_1","status":"open","clientAccessToken":"token","customerId":"cst_1"}"""
                : $$"""{"id":"{{Customer}}"}""";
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
        var session = await Get<PaymentService>().StartSessionAsync(Sam, plan, plan.Prices.Single(p => p.Months == 12), null, id => $"https://x/{id}");
        await SendAsync(session.Id);
    }

    private async Task SendAsync(long payment) =>
        Assert.That(await Get<PaymentStore>().SetSubmittedAsync(payment, Sam, _inner.Time.GetUtcNow().ToUnixTimeMilliseconds()), Is.True);

    private async Task<long> CheckAsync() =>
        (await Get<VerificationService>().StartSessionAsync(Sam, false, id => $"https://x/{id}")).Id;

    private async Task SendCheckAsync(long check) =>
        Assert.That(await Get<VerificationStore>().SetSubmittedAsync(check, Sam, _inner.Time.GetUtcNow().ToUnixTimeMilliseconds()), Is.True);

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
        await SendAsync(1);
        await WorkAsync(3);
        Assert.That(await NewsAsync(), Is.Empty, "told once");
        Assert.That(await Get<PaymentStore>().SetSubmittedAsync(1, "pippin.example", 0), Is.False, "not theirs");
    }

    [Test]
    public async Task ACardCheckThatGetsNowhereIsToldToo()
    {
        var check = await CheckAsync();
        Assert.That(Logged("Card check 1 (checkout session sess_1, customer cst_1) started"), Has.Length.EqualTo(1));
        await WorkAsync(5);
        Assert.That(await NewsAsync(), Is.Empty, "only looked at");

        // Sent when its two hours are all but over
        _inner.Time.Offset += TimeSpan.FromMinutes(114);
        await SendCheckAsync(check);
        await WorkAsync(1);
        Assert.That(await NewsAsync(), Is.Empty);
        await WorkAsync(2);
        Assert.That(Logged("Error: Card check 1"), Has.Length.EqualTo(1));
        Assert.That(await NewsAsync(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task EachTryKeepsItsOwnReason()
    {
        _mollie.Declined = true;
        await BuyAsync();
        await CheckAsync();
        await WorkAsync(3);
        Assert.That(await ResultsAsync(), Is.All.EqualTo((AttemptResult.Failed, "Not enough money")));

        // Another card, called off at the bank; one that ran out there; and one Mollie says nothing of
        foreach (var (id, status, result, why) in new[]
                 {
                     ("tr_2", "canceled", AttemptResult.Canceled, null),
                     ("tr_3", "expired", AttemptResult.Failed, "It ran out before the buyer confirmed it."),
                     ("tr_4", "failed", AttemptResult.Failed, "Mollie gave no reason."),
                 })
        {
            (_mollie.PaymentId, _mollie.Status, _mollie.Details) = (id, status, "{}");
            await WorkAsync(1);
            Assert.That(await ResultsAsync(), Is.All.EqualTo((result, (string?)why)), status);
        }
    }

    private async Task<(AttemptResult, string?)[]> ResultsAsync() =>
        [.. (await Get<PaymentAttempts>().LatestAsync(7)).Select(a => (a.Result, a.Why))];

    [Test]
    public async Task ASavedCardDeclinedAtOnceIsLoggedAndKept()
    {
        _mollie.Declined = true;
        var plan = (await Get<PlanStore>().GetAsync("veterans"))!;
        await Get<PaymentStore>().SetCustomerAsync(Sam, "cst_1", 0);
        var paid = await Get<PaymentService>().PayWithSavedCardAsync(Sam, plan, plan.Prices.Single(p => p.Months == 12), null,
            new SavedCard("cst_1", new MollieCard("mdt_1", "Visa", "4242", null)));
        Assert.That(paid, Has.Property("Status").EqualTo("failed").And.Property("Problem").EqualTo("Not enough money"));
        Assert.That(Logged("insufficient_funds (Not enough money)"), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task APaymentForAnotherAmountIsNotCalledNone()
    {
        await BuyAsync();
        _mollie.Declined = true;
        _mollie.Amount = "1.00";
        await WorkAsync(3);
        Assert.That(await NewsAsync(), Is.Empty);
    }

    [Test]
    public async Task TheAdminPagesShowWhatWentWrong()
    {
        // A card check that got nowhere, a purchase that was declined, and one only looked at
        await SendCheckAsync(await CheckAsync());
        await WorkAsync(3);
        _mollie.Declined = true;
        _mollie.Customer = _mollie.DeclinedCustomer = "cst_2";
        await BuyAsync();
        await WorkAsync(3);
        await Get<PaymentStore>().AddAsync(PaymentKind.Purchase, "pippin.example", "veterans", new PlanPrice(12, 5000), null, null,
            _inner.Time.GetUtcNow().ToUnixTimeMilliseconds(), "cst_3");
        await Get<PaymentStore>().SetSessionIdAsync(2, "sess_2");

        using var browser = _server.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{InvitationCodeServer.PublicDomain}"), AllowAutoRedirect = false,
        });
        await SignInAsAdminAsync(browser);
        var all = await browser.GetStringAsync("/admin/payments");
        Assert.That(all, Does.Contain("All (3)").And.Contain("Failed (2)").And.Contain("Got nowhere (1)"));
        Assert.That(all, Does.Contain("Not enough money").And.Contain("tr_1").And.Contain("not finished").And.Contain("Veterans, $50 / year"));
        var failed = await browser.GetStringAsync("/admin/payments?show=failed&days=7");
        Assert.That(failed, Does.Contain("Mollie made no payment. Nothing was charged.").And.Contain("sess_1").And.Not.Contain("pippin.example"));
        Assert.That(await browser.GetStringAsync("/admin/payments?show=nowhere"), Does.Not.Contain("Not enough money"));
        Assert.That(Regex.Replace(await browser.GetStringAsync("/admin"), "<[^>]+>|\\s+", " "), Does.Match("Failed payments +2 "));
        var person = await browser.GetStringAsync($"/admin/subscriptions/{Sam}?tab=billing");
        Assert.That(person, Does.Contain("Card checks").And.Contain("got nowhere").And.Contain("Not enough money"));

        // Tried again, and declined: that is what counts now
        _mollie.DeclinedCustomer = "cst_1";
        _mollie.PaymentId = "tr_9";
        await WorkAsync(1);
        Assert.That(await browser.GetStringAsync("/admin/payments"), Does.Contain("Failed (2)").And.Contain("Got nowhere (0)").And.Contain("tr_9"));
    }

    private async Task SignInAsAdminAsync(HttpClient browser)
    {
        const string Admin = "frodo.dotyou.cloud";
        _inner.IdentityHosts.Serve(InvitationCodeServer.Hosts[0], Admin, "free");
        _inner.IdentityHosts.Serve(InvitationCodeServer.Hosts[0], Sam, "free");
        await Get<AdminStore>().AddAsync(Admin, 0);
        var redirect = await browser.GetAsync($"/upgrade?id={Admin}&host={InvitationCodeServer.Hosts[0]}");
        var callback = _inner.YouAuthIdentity.Authorize(redirect.Headers.Location!.ToString());
        Assert.That((await browser.GetAsync(new Uri(callback).PathAndQuery)).StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
    }

    [Test]
    public async Task WhyACardWasDeclinedIsLoggedOnce()
    {
        _mollie.Declined = true;
        await BuyAsync();
        await CheckAsync();
        await WorkAsync(3);
        await WorkAsync(1);
        Assert.That(Logged("insufficient_funds (Not enough money)"), Has.Length.EqualTo(2), "the payment, and the card check");

        // Another card, on the same session
        _mollie.PaymentId = "tr_2";
        await WorkAsync(1);
        Assert.That(Logged("(tr_2, checkout session sess_1)"), Has.Length.EqualTo(1));
        Assert.That(await NewsAsync(), Is.Empty, "it did not get nowhere");
    }
}

using System.Net;
using System.Text;
using Homebase.SignupGuard;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Raven.Hosting.Tests;

/// <summary>A card check that verifies someone is told to the chat group once, against a stand-in for Mollie</summary>
public class CardVerifiedNewsTests
{
    private const string Sam = "sam.example";

    /// <summary>Every customer has one payment, of this status, by a card of its own</summary>
    private sealed class FakeMollie : HttpMessageHandler
    {
        public string Status { get; set; } = "paid";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var customer = parts[^1] == "payments" ? parts[^2] : "";
            var body = request.Method == HttpMethod.Delete ? ""
                : customer != "" ? $$$"""
                    {"_embedded":{"payments":[{"id":"tr_{{{customer}}}","status":"{{{Status}}}","customerId":"{{{customer}}}",
                    "mandateId":"mdt_1","amount":{"currency":"USD","value":"0.00"} }]} }
                    """
                : $$$"""{"id":"mdt_1","status":"valid","method":"creditcard","details":{"cardFingerprint":"{{{parts[^3]}}}"} }""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private InvitationCodeServer _inner = null!;
    private WebApplicationFactory<Program> _server = null!;
    private FakeMollie _mollie = null!;

    [SetUp]
    public void SetUp()
    {
        _inner = new InvitationCodeServer();
        _mollie = new FakeMollie();
        _server = _inner.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RavenHosting:Mollie:ApiKey", "test_key");
            builder.UseSetting("RavenHosting:Mollie:ProfileId", "pfl_test");
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient(MollieClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _mollie);
                // The test takes the news itself
                services.Remove(services.Single(s => s.ImplementationType == typeof(ChatNewsWorker)));
            });
        });
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        _inner.Dispose();
        _mollie.Dispose();
    }

    private async Task<CardCheckOutcome> CheckAsync(string customer)
    {
        var check = await _server.Services.GetRequiredService<VerificationStore>().AddCheckAsync(Sam, customer, true,
            _inner.Time.GetUtcNow().ToUnixTimeMilliseconds());
        var verifications = _server.Services.GetRequiredService<VerificationService>();
        // The return and the webhook both ask
        await verifications.SettleByIdAsync(check.Id);
        return await verifications.SettleAsync(check);
    }

    private async Task<string?> NewsAsync()
    {
        var guard = _server.Services.GetRequiredService<SignupGuardService>();
        if (await guard.NextNewsAsync() is not { } news)
        {
            return null;
        }
        await guard.NewsDoneAsync(news.Id);
        return news.Alert.ToString();
    }

    [Test]
    public async Task AVerifiedCardIsToldOnce()
    {
        Assert.That(await CheckAsync("cst_1"), Is.EqualTo(CardCheckOutcome.Verified));
        Assert.That(await NewsAsync(), Is.EqualTo($"event=card_verified identity={Sam} test=yes"));
        // Verified already
        Assert.That(await CheckAsync("cst_2"), Is.EqualTo(CardCheckOutcome.Verified));
        Assert.That(await NewsAsync(), Is.Null);
    }

    [Test]
    public async Task ADeclinedCardIsNotTold()
    {
        _mollie.Status = "failed";
        Assert.That(await CheckAsync("cst_1"), Is.EqualTo(CardCheckOutcome.Declined));
        Assert.That(await NewsAsync(), Is.Null);
    }
}

using Homebase.SignupGuard;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Raven.Hosting.Tests;

/// <summary>A card check that verifies someone is told to the chat group once, against a stand-in for Mollie</summary>
public class CardVerifiedNewsTests
{
    private const string Sam = "sam.example";

    private InvitationCodeServer _inner = null!;
    private WebApplicationFactory<Program> _server = null!;
    private FakeCardChecks _mollie = null!;

    [SetUp]
    public void SetUp()
    {
        _inner = new InvitationCodeServer();
        _mollie = new FakeCardChecks();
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

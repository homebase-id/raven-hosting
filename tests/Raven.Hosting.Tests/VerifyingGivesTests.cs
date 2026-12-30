using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Raven.Hosting.Tests;

/// <summary>
/// What verifying gives: email, a public page, and the more of what the identity's plan and Registered give. Here
/// Registered is 30 GB with 3 aliases, at $0.
/// </summary>
public class VerifyingGivesTests
{
    private const string Host = "provisioning.one.example";
    private const string Sam = "sam.example";
    private const long Gb = 1073741824;

    /// <summary>Every payment is a card's, paid</summary>
    private sealed class PaidMollie : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var body = request.Method == HttpMethod.Delete ? ""
                : parts[^1] == "payments" ? $$$"""
                    {"_embedded":{"payments":[{"id":"tr_{{{parts[^2]}}}","status":"paid","customerId":"{{{parts[^2]}}}",
                    "mandateId":"mdt_1","amount":{"currency":"USD","value":"0.00"} }]} }
                    """
                : """{"id":"mdt_1","status":"valid","method":"creditcard","details":{"cardFingerprint":"card"} }""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private InvitationCodeServer _inner = null!;
    private WebApplicationFactory<Program> _server = null!;
    private PaidMollie _mollie = null!;

    [SetUp]
    public async Task SetUp()
    {
        _inner = new InvitationCodeServer(seedPlans: false);
        _mollie = new PaidMollie();
        _server = _inner.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RavenHosting:Mollie:ApiKey", "test_key");
            builder.UseSetting("RavenHosting:Mollie:ProfileId", "pfl_test");
            builder.ConfigureServices(services =>
                services.AddHttpClient(MollieClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _mollie));
        });
        var plans = Get<PlanStore>();
        foreach (var plan in new PlanRequest[]
                 {
                     new("free", "Free", 5 * Gb, false),
                     new("registered", "Registered", 30 * Gb, true, ForSale: true, PublicEmail: true, EmailAliases: 3,
                         Prices: [new(12, 0)]),
                     new("invited-20", "Invited", 20 * Gb, true),
                     new("invited-50", "Invited big", 50 * Gb, true, EmailAliases: 10),
                     new("paid", "Paid", 100 * Gb, true, ForSale: true, Prices: [new(1, 500)]),
                 })
        {
            await plans.CreateAsync(plan);
        }
    }

    [TearDown]
    public void TearDown()
    {
        _server.Dispose();
        _inner.Dispose();
        _mollie.Dispose();
    }

    private T Get<T>() where T : notnull => _server.Services.GetRequiredService<T>();

    private VerificationService Verifications => Get<VerificationService>();

    private long Now => _inner.Time.GetUtcNow().ToUnixTimeMilliseconds();

    private async Task OnPlanAsync(string plan)
    {
        _inner.IdentityHosts.Serve(Host, Sam);
        await Get<PlanService>().GrantAsync(Sam, plan, PlanGrantSource.Code, null, Host);
    }

    private async Task VerifyAsync()
    {
        var check = await Get<VerificationStore>().AddCheckAsync(Sam, "cst_1", true, Now);
        Assert.That(await Verifications.SettleAsync(check), Is.EqualTo(CardCheckOutcome.Verified));
    }

    private FakeIdentityHosts.Identity Has => _inner.IdentityHosts.On(Host, Sam)!;

    private static FakeIdentityHosts.Identity Expected(string plan, long gb, int aliases) => new(plan, gb * Gb, true, true, aliases);

    [TestCase("free", "registered", 30, 3)]
    [TestCase("invited-20", "invited-20", 30, 3, TestName = "A smaller plan is kept, with Registered's storage")]
    [TestCase("invited-50", "invited-50", 50, 10, TestName = "A bigger plan keeps its storage and aliases")]
    public async Task VerifyingGivesTheMoreOfBothPlans(string plan, string after, long gb, int aliases)
    {
        await OnPlanAsync(plan);
        await VerifyAsync();

        Assert.That(Has, Is.EqualTo(Expected(after, gb, aliases)));
        Assert.That(await Get<PlanService>().ReconcileAsync(), Is.Empty, "and the daily check leaves it so");
    }

    [Test]
    public async Task SomeoneOnFreeWithMoreStorageKeepsIt()
    {
        _inner.IdentityHosts.Serve(Host, Sam, quotaBytes: 60 * Gb, publicWebPresence: false);
        await VerifyAsync();

        Assert.That(Has, Is.EqualTo(Expected("registered", 60, 3)));
    }

    [Test]
    public async Task ExtraStorageComesOnTop()
    {
        await OnPlanAsync("invited-20");
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.Storage, 7 * Gb, null, null, "admin", Now);
        await VerifyAsync();

        Assert.That(Has.QuotaBytes, Is.EqualTo(37 * Gb));
    }

    [Test]
    public async Task WhatAnAdminTurnedOffStaysOff()
    {
        await OnPlanAsync("invited-20");
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicEmail, 0, null, null, "admin", Now);
        await VerifyAsync();

        Assert.That(Has.EmailEnabled, Is.False);
    }

    [TestCase("free", "free", 5)]
    [TestCase("invited-20", "invited-20", 20)]
    public async Task RevokingTakesItAllBackAndRestoringGivesItAgain(string plan, string after, long gb)
    {
        await OnPlanAsync(plan);
        await VerifyAsync();
        var verified = Has;

        Assert.That(await Verifications.RevokeAsync(Sam, "admin"), Is.True);
        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled, Has.EmailAliasLimit), Is.EqualTo((after, gb * Gb, false, 0)));

        Assert.That(await Verifications.RestoreAsync(Sam), Is.True);
        Assert.That(Has, Is.EqualTo(verified));
    }

    [TestCase(true, "registered")]
    [TestCase(false, "free")]
    public async Task APaidPlanThatEndsGoesToRegisteredWhenVerified(bool isVerified, string after)
    {
        await OnPlanAsync("free");
        if (isVerified)
        {
            await VerifyAsync();
        }
        var paid = (await Get<PlanStore>().GetAsync("paid"))!;
        var subscriptions = Get<SubscriptionService>();
        var bought = await subscriptions.BuyAsync(Sam, paid, paid.Prices[0], Host, InvoicePaidBy.TestCheckout, "test-1");
        Assert.That((Has.PlanId, Has.QuotaBytes), Is.EqualTo(("paid", 100 * Gb)));

        await subscriptions.EndNowAsync(bought.Id, "admin");

        Assert.That((Has.PlanId, Has.EmailEnabled), Is.EqualTo((after, isVerified)));
    }

    [Test]
    public async Task SomeoneVerifiedBeforeGetsTheRestOnce()
    {
        await OnPlanAsync("free");
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicWebPresence, 1, null, null, VerificationService.AddedBy, Now);
        await Get<VerificationStore>().AddAsync(Sam, VerificationMethod.CardCheck, "tr_old", "card", true, Now);

        await Verifications.GiveDueAsync();
        Assert.That(Has, Is.EqualTo(Expected("registered", 30, 3)));

        // An admin takes email away: it is not given again
        var email = (await Get<AddOnStore>().ListAsync(Sam)).Single(a => a.Kind == AddOnKind.PublicEmail);
        await Get<AddOnStore>().RemoveAsync(Sam, email.Id, "admin", Now);
        await Verifications.GiveDueAsync();
        Assert.That((await Get<AddOnStore>().ListAsync(Sam)).Count(a => a.Kind == AddOnKind.PublicEmail), Is.EqualTo(1));
    }

    [TestCase(true, false, 50, VerifyState.Offered, TestName = "A page but no email: offered")]
    [TestCase(true, true, 20, VerifyState.Offered, TestName = "A page and email, but less storage: offered")]
    [TestCase(true, true, 50, VerifyState.HasPage, TestName = "Nothing to add: not offered")]
    [TestCase(true, null, 50, VerifyState.HasPage, TestName = "A host that does not say: not offered")]
    [TestCase(false, null, 50, VerifyState.Offered, TestName = "No page: offered")]
    public async Task ItIsOfferedWhenItAddsSomething(bool page, bool? email, long gb, VerifyState expected)
    {
        var now = new IdentityOnHost(Sam, "invited-50", gb * Gb, page, EmailEnabled: email);

        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(expected));
    }

    [Test]
    public async Task ChoosingRegisteredGivesItWithoutReplacingThePlan()
    {
        await OnPlanAsync("invited-50");
        await VerifyAsync();
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(QuotaBytes: 80 * Gb));

        await Verifications.RegisterAsync(Sam);

        Assert.That((Has.PlanId, Has.QuotaBytes), Is.EqualTo(("invited-50", 80 * Gb)));
        Assert.That(await Get<SubscriptionService>().OwnedByAsync(Sam), Is.Null);
    }

    [Test]
    public async Task RegisteringNeedsTheCardCheck()
    {
        await OnPlanAsync("invited-20");
        await Verifications.RegisterAsync(Sam);

        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled), Is.EqualTo(("invited-20", 20 * Gb, false)));
    }
}

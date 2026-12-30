using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Raven.Hosting.Components.Admin;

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

    private InvitationCodeServer _inner = null!;
    private WebApplicationFactory<Program> _server = null!;
    private FakeCardChecks _mollie = null!;

    [SetUp]
    public async Task SetUp()
    {
        _inner = new InvitationCodeServer(seedPlans: false);
        _mollie = new FakeCardChecks();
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

    [TestCase(true, false, 50, VerifyState.OfferedMore, TestName = "A page but no email: offered")]
    [TestCase(true, true, 20, VerifyState.OfferedMore, TestName = "A page and email, but less storage: offered")]
    [TestCase(true, true, 50, VerifyState.HasPage, TestName = "Nothing to add: not offered")]
    [TestCase(true, null, 50, VerifyState.HasPage, TestName = "A host that does not say: not offered")]
    [TestCase(false, null, 50, VerifyState.Offered, TestName = "No page: offered")]
    public async Task ItIsOfferedWhenItAddsSomething(bool page, bool? email, long gb, VerifyState expected)
    {
        var now = new IdentityOnHost(Sam, "invited-50", gb * Gb, page, EmailEnabled: email);

        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(expected));
    }

    [Test]
    public async Task FewerAliasesIsSomethingToAddToo()
    {
        var now = new IdentityOnHost(Sam, "invited-50", 50 * Gb, true, EmailEnabled: true, EmailAliasLimit: 1);

        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(VerifyState.OfferedMore));
    }

    [Test]
    public async Task RevokingLeavesTheStorageTheyHadOnFree()
    {
        _inner.IdentityHosts.Serve(Host, Sam, quotaBytes: 60 * Gb);
        await VerifyAsync();

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled), Is.EqualTo(("free", 60 * Gb, false)));
    }

    [Test]
    public async Task RevokingEndsRegisteredBoughtAtNothing()
    {
        await OnPlanAsync("free");
        var registered = (await Get<PlanStore>().RegisteredAsync())!;
        await Get<SubscriptionService>().BuyAsync(Sam, registered, registered.Prices[0], Host, InvoicePaidBy.Free, "test-1");
        await VerifyAsync();

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled), Is.EqualTo(("free", 5 * Gb, false)));
        Assert.That(await Get<SubscriptionService>().OwnedByAsync(Sam), Is.Null);
    }

    [Test]
    public async Task APaidPlanThatEndsGivesNoLessThanFree()
    {
        await Get<PlanStore>().UpdateAsync("free", new PlanChange(QuotaBytes: 60 * Gb));
        await OnPlanAsync("free");
        await VerifyAsync();
        var paid = (await Get<PlanStore>().GetAsync("paid"))!;
        var bought = await Get<SubscriptionService>().BuyAsync(Sam, paid, paid.Prices[0], Host, InvoicePaidBy.TestCheckout, "test-1");

        await Get<SubscriptionService>().EndNowAsync(bought.Id, "admin");

        Assert.That(Has, Is.EqualTo(Expected("registered", 60, 3)));
    }

    [Test]
    public async Task AMoveOffFreeThatDidNotGetThroughIsTriedAgain()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        await Get<PlanService>().GrantAsync(Sam, "free", PlanGrantSource.Code, null, Host);

        await Verifications.GiveDueAsync();

        Assert.That(Has, Is.EqualTo(Expected("registered", 30, 3)));
    }

    [Test]
    public async Task SomeoneAnAdminPutOnFreeStaysThere()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        await Get<PlanService>().GrantAsync(Sam, "free", PlanGrantSource.Admin, null, Host, madeBy: "admin");

        await Verifications.GiveDueAsync();

        Assert.That(Has.PlanId, Is.EqualTo("free"));
    }

    [Test]
    public async Task SomeoneRevokedStaysOffRegistered()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        await Verifications.RevokeAsync(Sam, "admin");

        await Verifications.GiveDueAsync();

        Assert.That((Has.PlanId, Has.EmailEnabled), Is.EqualTo(("free", false)));
    }

    [Test]
    public async Task APageOfTheirOwnIsEnoughForAnotherPlanAtNothing()
    {
        var plans = Get<PlanStore>();
        var other = await plans.CreateAsync(new PlanRequest("other", "Other", 50 * Gb, true, ForSale: true, Prices: [new(1, 0)]));
        var registered = (await plans.RegisteredAsync())!;
        var now = new IdentityOnHost(Sam, "invited-50", 50 * Gb, true, EmailEnabled: false);

        Assert.That(await Verifications.MustVerifyForAsync(other, other.Prices[0], Sam, now), Is.False);
        Assert.That(await Verifications.MustVerifyForAsync(registered, registered.Prices[0], Sam, now), Is.True);
    }

    [Test]
    public async Task SomeoneLeavingAGroupIsOfferedItWhateverTheyHaveNow()
    {
        await OnPlanAsync("free");
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicWebPresence, 1, null, null, "admin", Now);
        var now = new IdentityOnHost(Sam, "family", 50 * Gb, true, EmailEnabled: true, EmailAliasLimit: 5);
        await JoinFamilyAsync();
        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(VerifyState.HasPage));

        await Get<SubscriptionService>().LeaveAsync(Sam);

        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(VerifyState.OfferedMore));
    }

    [TestCase(PlanGrantSource.Code, null)]
    [TestCase(PlanGrantSource.Admin, "admin")]
    public async Task RevokingLeavesARegisteredThatVerifyingDidNotGive(string source, string? by)
    {
        _inner.IdentityHosts.Serve(Host, Sam);
        await Get<PlanService>().GrantAsync(Sam, "registered", source, null, Host, madeBy: by);
        await VerifyAsync();

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That(Has, Is.EqualTo(Expected("registered", 30, 3)));
    }

    [Test]
    public async Task RevokingTakesTheRegisteredAPaidPlanEndedIn()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        var paid = (await Get<PlanStore>().GetAsync("paid"))!;
        var bought = await Get<SubscriptionService>().BuyAsync(Sam, paid, paid.Prices[0], Host, InvoicePaidBy.TestCheckout, "test-1");
        await Get<SubscriptionService>().EndNowAsync(bought.Id, "admin");

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That((Has.PlanId, Has.EmailEnabled), Is.EqualTo(("free", false)));
    }

    [Test]
    public async Task AnOldGrantWhoseHostDidNotAnswerIsTriedAgain()
    {
        await OnPlanAsync("invited-20");
        await ForgetGrantedStorageAsync();
        foreach (var host in InvitationCodeServer.Hosts.Append(Host))
        {
            _inner.IdentityHosts.Broken[host] = HttpStatusCode.ServiceUnavailable;
        }
        await VerifyAsync();
        Assert.That(Has.QuotaBytes, Is.EqualTo(20 * Gb));
        _inner.IdentityHosts.Broken.Clear();

        await Verifications.GiveDueAsync();

        Assert.That(Has, Is.EqualTo(Expected("invited-20", 30, 3)));
    }

    [Test]
    public async Task SomeoneAnAdminPutOnFreeStaysThereWhenRegisteredGivesMore()
    {
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(EmailAliases: 0));
        await OnPlanAsync("free");
        await VerifyAsync();
        await Get<PlanService>().GrantAsync(Sam, "free", PlanGrantSource.Admin, null, Host, madeBy: "admin");
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(EmailAliases: 3));

        await Verifications.GiveDueAsync();

        Assert.That((Has.PlanId, Has.EmailAliasLimit), Is.EqualTo(("free", 3)));
    }

    [Test]
    public async Task SomeoneWhosePageAnAdminTurnedOffGetsNothingNew()
    {
        await OnPlanAsync("free");
        await Get<VerificationStore>().AddAsync(Sam, VerificationMethod.CardCheck, "tr_old", "card", true, Now);
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicWebPresence, 0, null, null, "admin", Now);

        await Verifications.GiveDueAsync();

        Assert.That((await Get<AddOnStore>().ListAsync(Sam)).Select(a => a.AddedBy), Is.EqualTo(new[] { "admin" }));
        Assert.That(Has.PlanId, Is.EqualTo("free"));
    }

    [Test]
    public async Task RestoringWhileTheHourlyCheckRunsGivesItOnce()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        await Verifications.RevokeAsync(Sam, "admin");

        await Task.WhenAll(Verifications.RestoreAsync(Sam), Verifications.GiveDueAsync(), Verifications.GiveDueAsync());

        Assert.That((await Get<AddOnStore>().ListAsync(Sam)).Where(a => a.IsActive).Select(a => a.Kind), Is.Unique);
    }

    [Test]
    public async Task EmailAnAdminTurnedOffIsNotOffered()
    {
        await OnPlanAsync("invited-50");
        await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicEmail, 0, null, null, "admin", Now);
        var now = new IdentityOnHost(Sam, "invited-50", 50 * Gb, true, EmailEnabled: false, EmailAliasLimit: 10);

        Assert.That(await Verifications.StateAsync(Sam, now), Is.EqualTo(VerifyState.HasPage));

        await VerifyAsync();
        Assert.That(await Verifications.HasEmailAsync(Sam), Is.False);
    }

    private async Task<string> PlansPageAsync()
    {
        using var browser = SignedIn();
        browser.DefaultRequestHeaders.Add(UpgradePage.PlanNowHeader, "1");
        return await browser.GetStringAsync("/upgrade");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MoreStorageIsOfferedToSomeoneVerifiedOnlyWhenTheyCanHaveIt(bool isTakenAway)
    {
        await OnPlanAsync("invited-20");
        await VerifyAsync();
        if (isTakenAway)
        {
            var storage = (await Get<AddOnStore>().ListAsync(Sam)).Single(a => a.Kind == AddOnKind.MinimumStorage);
            await Get<AddOnStore>().RemoveAsync(Sam, storage.Id, "admin", Now);
            await Get<PlanService>().ReapplyAsync(Sam);
        }
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(QuotaBytes: 80 * Gb));

        Assert.That((await PlansPageAsync()).Contains("Get Registered"), Is.EqualTo(!isTakenAway));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SomeoneLeavingAGroupIsToldOfAPageOnlyWithoutOneOfTheirOwn(bool hasOwn)
    {
        await OnPlanAsync("free");
        if (hasOwn)
        {
            await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicWebPresence, 1, null, null, "admin", Now);
        }
        await JoinFamilyAsync();
        await Get<SubscriptionService>().LeaveAsync(Sam);
        _inner.IdentityHosts.Serve(Host, Sam, "family", 10 * Gb);

        var page = await PlansPageAsync();

        Assert.That(page, Does.Contain("Before you go to the free plan"));
        Assert.That(page.Contains("<strong>A public profile and blog</strong>"), Is.EqualTo(!hasOwn));
    }

    [Test]
    public async Task APlanBoughtMeanwhileIsNotReplaced()
    {
        await OnPlanAsync("free");
        var read = (await Get<PlanGrantStore>().CurrentForAsync(Sam))!;
        var bought = await Get<PlanService>().GrantAsync(Sam, "paid", PlanGrantSource.Purchase, null, Host);

        var latest = await Get<PlanService>().GrantAsync(Sam, "registered", PlanGrantSource.Admin, null, Host, after: read.Id);

        Assert.That((latest.Id, Has.PlanId), Is.EqualTo((bought.Id, "paid")));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TakingItBackIsFinishedWhenItStoppedHalfWay(bool isReset)
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        var verification = (await Verifications.ForAsync(Sam))!;
        foreach (var addOn in await Get<AddOnStore>().ListAsync(Sam))
        {
            await Get<AddOnStore>().RemoveAsync(Sam, addOn.Id, "admin", Now);
        }
        await (isReset
            ? Get<VerificationStore>().DeleteAsync(verification.Id, Sam)
            : Get<VerificationStore>().SetRevokedAsync(verification.Id, Now, "admin"));

        await Verifications.GiveDueAsync();

        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled), Is.EqualTo(("free", 5 * Gb, false)));
    }

    [Test]
    public async Task ARevokeThatOnlyTookTheAddOnsCanBeDoneAgain()
    {
        await OnPlanAsync("invited-20");
        await VerifyAsync();
        foreach (var addOn in await Get<AddOnStore>().ListAsync(Sam))
        {
            await Get<AddOnStore>().RemoveAsync(Sam, addOn.Id, "admin", Now);
        }
        await Verifications.GiveDueAsync();

        Assert.That(await Verifications.RevokeAsync(Sam, "admin"), Is.True);

        Assert.That((Has.PlanId, Has.QuotaBytes, Has.EmailEnabled), Is.EqualTo(("invited-20", 20 * Gb, false)));
    }

    [Test]
    public async Task APageAnAdminTookAwayStaysAway()
    {
        await OnPlanAsync("free");
        var page = await Get<AddOnStore>().AddAsync(Sam, AddOnKind.PublicWebPresence, 1, null, null, VerificationService.AddedBy, Now);
        await Get<VerificationStore>().AddAsync(Sam, VerificationMethod.CardCheck, "tr_old", "card", true, Now);
        await Get<AddOnStore>().RemoveAsync(Sam, page.Id, "admin", Now);

        await Verifications.GiveDueAsync();
        Assert.That((Has.PlanId, Has.PublicWebPresence), Is.EqualTo(("free", false)));

        var paid = (await Get<PlanStore>().GetAsync("paid"))!;
        var bought = await Get<SubscriptionService>().BuyAsync(Sam, paid, paid.Prices[0], Host, InvoicePaidBy.TestCheckout, "test-1");
        await Get<SubscriptionService>().EndNowAsync(bought.Id, "admin");
        Assert.That((Has.PlanId, Has.PublicWebPresence), Is.EqualTo(("registered", false)));
    }

    [Test]
    public async Task RevokingLeavesThePageTheirFreePlanGave()
    {
        await Get<PlanStore>().UpdateAsync("free", new PlanChange(PublicWebPresence: true));
        await OnPlanAsync("free");
        await Get<PlanStore>().UpdateAsync("free", new PlanChange(PublicWebPresence: false));
        await VerifyAsync();

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That((Has.PlanId, Has.PublicWebPresence), Is.EqualTo(("free", true)));
    }

    [TestCase(false, TestName = "Someone on a family plan keeps just their share")]
    [TestCase(true, TestName = "So does the one who bought it")]
    public async Task AFamilyPlansShareStaysAsItIs(bool isOwner)
    {
        var family = await Get<PlanStore>().CreateAsync(new PlanRequest("family", "Family", 100 * Gb, true, ForSale: true,
            Prices: [new(1, 900)], Seats: 5));
        var owner = isOwner ? Sam : "owner.example";
        _inner.IdentityHosts.Serve(Host, Sam);
        _inner.IdentityHosts.Serve(Host, owner);
        var bought = await Get<SubscriptionService>().BuyAsync(owner, family, family.Prices[0], Host,
            InvoicePaidBy.TestCheckout, "test-1");
        await Get<PlanService>().GrantAsync(Sam, "family", isOwner ? PlanGrantSource.Purchase : PlanGrantSource.Group, null, Host,
            quotaBytes: 10 * Gb, subscriptionId: bought.Id);

        await VerifyAsync();
        Assert.That(Has, Is.EqualTo(Expected("family", 10, 3)));
        Assert.That(await Get<PlanService>().ReconcileAsync(), Is.Empty, "and the daily check leaves it so");

        await Get<PlanService>().GrantAsync(Sam, "invited-20", PlanGrantSource.Code, null, Host);
        Assert.That(Has.QuotaBytes, Is.EqualTo(30 * Gb), "off the family plan, the minimum counts again");
    }

    [Test]
    public async Task ASmallerPlanIsNotTooSmallWithTheMinimum()
    {
        var smaller = (await Get<PlanStore>().GetAsync("invited-20"))!;
        var now = new IdentityOnHost(Sam, "registered", 30 * Gb, true, UsedBytes: 25 * Gb);

        Assert.That(PlanFit.Of(smaller, now).CanChoose, Is.False);
        Assert.That(PlanFit.Of(smaller, now with { MinimumBytes = 30 * Gb }), Is.EqualTo(new PlanFit("The same space as now", true)));
    }

    private async Task ForgetGrantedStorageAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={_inner.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE plan_grants SET quota_bytes = NULL;";
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task AnOldGrantThatDoesNotSayItsStorageGetsTheMinimumToo()
    {
        await OnPlanAsync("invited-20");
        await ForgetGrantedStorageAsync();

        await VerifyAsync();

        Assert.That(Has, Is.EqualTo(Expected("invited-20", 30, 3)));
    }

    [Test]
    public async Task RevokingGivesBackTheStorageAnOldGrantDidNotSay()
    {
        await OnPlanAsync("free");
        await ForgetGrantedStorageAsync();
        _inner.IdentityHosts.Serve(Host, Sam, quotaBytes: 60 * Gb);
        await VerifyAsync();

        await Verifications.RevokeAsync(Sam, "admin");

        Assert.That((Has.PlanId, Has.QuotaBytes), Is.EqualTo(("free", 60 * Gb)));
    }

    //
    // Choosing Registered on the plans
    //

    private HttpClient SignedIn()
    {
        var context = new DefaultHttpContext { RequestServices = _server.Services };
        Get<UpgradeSession>().Write(context, new UpgradeSession.Data(Sam, Host));
        var browser = _server.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
            BaseAddress = new Uri($"https://{InvitationCodeServer.PublicDomain}"),
        });
        browser.DefaultRequestHeaders.Add("Cookie", context.Response.Headers.SetCookie.ToString().Split(';')[0]);
        return browser;
    }

    private async Task<string?> ChooseRegisteredAsync()
    {
        using var browser = SignedIn();
        return (await browser.GetAsync("/upgrade/confirm?plan=registered")).Headers.Location?.ToString();
    }

    [Test]
    public async Task ChoosingItNeedsTheCardCheckAndIsNeverTooSmall()
    {
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(QuotaBytes: 1 * Gb));
        await OnPlanAsync("invited-50");
        var before = Has;

        Assert.That(await ChooseRegisteredAsync(), Is.EqualTo(VerifyPages.Root));
        Assert.That(Has, Is.EqualTo(before));
    }

    [Test]
    public async Task ChoosingItVerifiedGivesWhatItGivesMoreOfNow()
    {
        await OnPlanAsync("invited-50");
        await VerifyAsync();
        await Get<PlanStore>().UpdateAsync("registered", new PlanChange(QuotaBytes: 80 * Gb));

        Assert.That(await ChooseRegisteredAsync(), Is.EqualTo(VerifyPages.Root));

        Assert.That((Has.PlanId, Has.QuotaBytes), Is.EqualTo(("invited-50", 80 * Gb)));
    }

    [Test]
    public async Task ChoosingItLeavesAPaidPlanAsItIs()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        var paid = (await Get<PlanStore>().GetAsync("paid"))!;
        var bought = await Get<SubscriptionService>().BuyAsync(Sam, paid, paid.Prices[0], Host, InvoicePaidBy.TestCheckout, "test-1");

        Assert.That(await ChooseRegisteredAsync(), Is.EqualTo(VerifyPages.Root));

        Assert.That((Has.PlanId, Has.QuotaBytes), Is.EqualTo(("paid", 100 * Gb)));
        Assert.That((await Get<SubscriptionService>().OwnedByAsync(Sam))!.Subscription.PlanId, Is.EqualTo(bought.PlanId));
    }

    [Test]
    public async Task ChoosingItDoesNotGiveBackWhatAnAdminTookAway()
    {
        await OnPlanAsync("invited-20");
        await VerifyAsync();
        var email = (await Get<AddOnStore>().ListAsync(Sam)).Single(a => a.Kind == AddOnKind.PublicEmail);
        await Get<AddOnStore>().RemoveAsync(Sam, email.Id, "admin", Now);
        await Get<PlanService>().ReapplyAsync(Sam);

        await ChooseRegisteredAsync();

        Assert.That(Has.EmailEnabled, Is.False);
    }

    //
    // What the pages say
    //

    [TestCase("free", "They move to Registered.", "so 30 GB")]
    [TestCase("invited-50", "They stay on this plan.", "so 50 GB")]
    [TestCase("registered", "This is what people get when they verify.", "they keep those")]
    public async Task AFreePlansPageSaysWhatVerifyingDoes(string plan, params string[] says)
    {
        await using var renderer = new HtmlRenderer(_server.Services, _server.Services.GetRequiredService<ILoggerFactory>());
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Plan"] = await Get<PlanStore>().GetAsync(plan) });

        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<VerifyingNote>(parameters)).ToHtmlString());

        TestContext.Out.WriteLine(html);
        Assert.That(says.Where(text => !html.Contains(text)), Is.Empty);
    }

    [Test]
    public async Task SomeoneVerifiedLeavingAGroupIsNotAskedToRegister()
    {
        await OnPlanAsync("free");
        await VerifyAsync();
        await JoinFamilyAsync();
        await Get<SubscriptionService>().LeaveAsync(Sam);

        using var browser = SignedIn();
        browser.DefaultRequestHeaders.Add(UpgradePage.PlanNowHeader, "1");
        var page = await browser.GetStringAsync("/upgrade");

        Assert.That(page, Does.Contain("You are off owner.example").And.Not.Contain("Before you go to the free plan"));
    }

    private async Task JoinFamilyAsync()
    {
        var family = await Get<PlanStore>().CreateAsync(new PlanRequest("family", "Family", 100 * Gb, true, ForSale: true,
            Prices: [new(1, 900)], Seats: 5));
        _inner.IdentityHosts.Serve(Host, "owner.example");
        var bought = await Get<SubscriptionService>().BuyAsync("owner.example", family, family.Prices[0], Host,
            InvoicePaidBy.TestCheckout, "test-1");
        await Get<SubscriptionStore>().AddMemberAsync(bought.Id, Sam, 10 * Gb, active: true, Now);
    }
}

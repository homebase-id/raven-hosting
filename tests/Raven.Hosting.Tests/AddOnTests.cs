using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Raven.Hosting.Tests;

/// <summary>What an identity gets of email, its plan and add-ons together, and how the service gives it out</summary>
public class AddOnTests
{
    private const string Sam = "sam.example";

    private static PlanGrant Grant(bool? publicEmail, int? emailAliases) => new(1, Sam, "free", 1, true, "admin", "r",
        "applied", null, null, 0, null, null, 0, 0, null, PublicEmail: publicEmail, EmailAliases: emailAliases);

    private static AddOn Of(long id, string kind, long amount) =>
        new(id, Sam, kind, amount, null, null, null, 0, null, null);

    [Test]
    public void EmailIsThePlansOrTheLatestActiveAddOns()
    {
        static bool? Email(bool? plan, params AddOn[] addOns) => Entitlement.Of(Grant(plan, 0), addOns).EmailEnabled;
        var on = Of(1, AddOnKind.PublicEmail, 1);
        var off = Of(2, AddOnKind.PublicEmail, 0);

        Assert.That(Email(true), Is.True);
        Assert.That(Email(false), Is.False);
        Assert.That(Email(null), Is.Null, "the plan's is not known");
        Assert.That(Email(false, on), Is.True);
        Assert.That(Email(null, on), Is.True);
        Assert.That(Email(true, off, on), Is.False, "the latest, whatever the order");
        Assert.That(Email(false, on, off with { RemovedAt = 1 }), Is.True, "a removed one does not count");
        Assert.That(Email(false, Of(3, AddOnKind.PublicWebPresence, 1)), Is.False, "another kind");
    }

    [Test]
    public void AliasesAreThePlansPlusEveryActiveAddOn()
    {
        static int? Aliases(int? plan, params AddOn[] addOns) => Entitlement.Of(Grant(true, plan), addOns).EmailAliasLimit;
        var two = Of(1, AddOnKind.EmailAliases, 2);
        var five = Of(2, AddOnKind.EmailAliases, 5);

        Assert.That(Aliases(3), Is.EqualTo(3));
        Assert.That(Aliases(3, two, five), Is.EqualTo(10));
        Assert.That(Aliases(3, two, five with { RemovedAt = 1 }), Is.EqualTo(5));
        Assert.That(Aliases(null, two), Is.Null, "the plan's are not known");
        Assert.That(Aliases(int.MaxValue, two), Is.EqualTo(int.MaxValue));
    }

    [Test]
    public async Task AnEmailAddOnGivenOrTakenAwayByAnAdminIsSetOnTheHostStraightAway()
    {
        await using var server = new InvitationCodeServer();
        var host = InvitationCodeServer.Hosts[0];
        server.IdentityHosts.Serve(host, Sam);
        using var browser = server.Browser();
        await server.Services.GetRequiredService<PlanService>().GrantAsync(Sam, "free", null, null, null);
        await server.SignInAsAdminAsync(browser, server.Services.GetRequiredService<AdminStore>());
        const string Path = $"/admin/subscriptions/{Sam}/add-ons";
        async Task<string> PageAsync() => await browser.GetStringAsync($"/admin/subscriptions/{Sam}?tab=addons");

        await browser.PostFormAsync(Path, await PageAsync(), ("kind", AddOnKind.PublicEmail));
        await browser.PostFormAsync(Path, await PageAsync(), ("kind", AddOnKind.EmailAliases), ("amount", "3"));

        Assert.That((server.IdentityHosts.On(host, Sam)!.EmailEnabled, server.IdentityHosts.On(host, Sam)!.EmailAliasLimit),
            Is.EqualTo((true, 3)));
        Assert.That(await PageAsync(), Does.Contain("3 email aliases"));

        foreach (var addOn in await server.Services.GetRequiredService<AddOnStore>().ListAsync(Sam))
        {
            await browser.PostFormAsync($"{Path}/{addOn.Id}/remove", await PageAsync());
        }
        Assert.That((server.IdentityHosts.On(host, Sam)!.EmailEnabled, server.IdentityHosts.On(host, Sam)!.EmailAliasLimit),
            Is.EqualTo((false, 0)));
    }

    [Test]
    public async Task ADatabaseFromBeforeTheEmailValuesGetsThemAtStartup()
    {
        await using var server = new InvitationCodeServer(seedPlans: false);
        var plan = await new PlanStore(server.DatabasePath).CreateAsync(
            new PlanRequest("mail", "Mail", 1048576, true, PublicEmail: true, EmailAliases: 4));
        var (grant, _) = await new PlanGrantStore(server.DatabasePath).CreateAsync(Sam, plan, null, null, null, 0);
        await using (var connection = new SqliteConnection($"Data Source={server.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "ALTER TABLE plan_grants DROP COLUMN public_email; ALTER TABLE plan_grants DROP COLUMN email_aliases;";
            await command.ExecuteNonQueryAsync();
        }

        var filled = (await server.Services.GetRequiredService<PlanGrantStore>().GetAsync(grant.Id))!;

        Assert.That((filled.PublicEmail, filled.EmailAliases), Is.EqualTo(((bool?)true, (int?)4)));
    }

    [Test]
    public async Task APaidPlanKeepsTheEmailItWasBoughtWithUntilItIsBoughtAgain()
    {
        await using var server = new InvitationCodeServer();
        server.IdentityHosts.Serve(InvitationCodeServer.Hosts[0], Sam);
        var plans = server.Services.GetRequiredService<PlanStore>();
        var subscriptions = server.Services.GetRequiredService<SubscriptionService>();
        const long Gb = 1L << 30;
        var family = await plans.CreateAsync(new PlanRequest("family", "Family", 100 * Gb, true, ForSale: true,
            Prices: [new(1, 1000)], PublicEmail: true, EmailAliases: 5, Seats: 5));
        (bool, int) Email()
        {
            var has = server.IdentityHosts.On(InvitationCodeServer.Hosts[0], Sam)!;
            return (has.EmailEnabled, has.EmailAliasLimit);
        }

        var bought = await subscriptions.BuyAsync(Sam, family, family.Prices[0], null, "test");
        Assert.That(Email(), Is.EqualTo((true, 5)));

        var edited = (await plans.UpdateAsync("family", new PlanChange(PublicEmail: false, EmailAliases: 2)))!;
        var member = (await server.Services.GetRequiredService<SubscriptionStore>().MembersAsync(bought.Id)).Single();
        await subscriptions.SetSharesAsync(bought.Id, Sam, new Dictionary<long, long> { [member.Id] = 10 * Gb });
        Assert.That(server.IdentityHosts.On(InvitationCodeServer.Hosts[0], Sam)!.QuotaBytes, Is.EqualTo(10 * Gb));
        Assert.That(Email(), Is.EqualTo((true, 5)), "a new share");

        await subscriptions.BuyAsync(Sam, edited, edited.Prices[0], null, "test");
        Assert.That(Email(), Is.EqualTo((false, 2)), "bought again");

        await subscriptions.DetachAsync(Sam, "test");
        edited = (await plans.UpdateAsync("family", new PlanChange(PublicEmail: true, EmailAliases: 7)))!;
        await subscriptions.BuyAsync(Sam, edited, edited.Prices[0], null, "test");
        Assert.That(Email(), Is.EqualTo((true, 7)), "bought again by an owner who had left their seat");
    }

    // The names odin-core reads them by
    [Test]
    public async Task BothSignupAnswersCarryTheEmailValuesByName()
    {
        await using var server = new InvitationCodeServer();
        await server.Services.GetRequiredService<PlanStore>().UpdateAsync("free", new PlanChange(PublicEmail: true, EmailAliases: 2));
        var code = await server.CreateCodeAsync();
        using var host = server.ClientWithKey(InvitationCodeServer.SignupKey);
        async Task<JsonElement> UseAsync(string url, object body)
        {
            var response = await host.PostAsJsonAsync(url, body);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var byCode = (await UseAsync("/api/v1/invitation-codes/use", new { code = code.Code })).GetProperty("code");
        var byGuard = (await UseAsync("/api/v1/signup-guard/use",
            new { domain = Sam, server = InvitationCodeServer.Hosts[0], withoutCode = true })).GetProperty("plan");

        foreach (var answer in new[] { byCode, byGuard })
        {
            Assert.That(answer.GetProperty("emailEnabled").GetBoolean(), Is.True);
            Assert.That(answer.GetProperty("emailAliasLimit").GetInt32(), Is.EqualTo(2));
        }
    }
}

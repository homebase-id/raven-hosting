using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Raven.Hosting.Tests;

/// <summary>
/// Granting plans: finding the host that serves an identity, setting the plan and what it gives there, and what a
/// grant becomes on each answer; retries and the daily reconcile. Against a temp database with the test server's
/// plans, and <see cref="FakeIdentityHosts"/>.
/// </summary>
public class PlanServiceTests
{
    private const string One = "provisioning.one.example";
    private const string Two = "provisioning.two.example";
    private const string Three = "provisioning.three.example";
    private const string Frodo = "frodo.dotyou.cloud";

    private string _path = null!;
    private PlanGrantStore _store = null!;
    private PlanStore _planStore = null!;
    private FakeIdentityHosts _hosts = null!;
    private ManualTime _time = null!;
    private PlanService _plans = null!;
    private AddOnStore _addOns = null!;

    [SetUp]
    public async Task SetUp()
    {
        _path = TempDatabase.NewPath();
        _store = new PlanGrantStore(_path);
        _planStore = new PlanStore(_path);
        foreach (var plan in InvitationCodeServer.Plans)
        {
            await _planStore.CreateAsync(plan);
        }
        _hosts = new FakeIdentityHosts();
        _time = new ManualTime();
        _addOns = new AddOnStore(_path);
        _plans = new PlanService(_store, _planStore, _addOns, new PlanHosts([One, Two, Three], FakeIdentityHosts.PlanKey),
            new SingleHandlerFactory(_hosts), _time, NullLogger<PlanService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _hosts.Dispose();
        TempDatabase.Delete(_path);
    }

    //
    // Finding the host
    //

    [Test]
    public async Task TheHintIsAskedFirst()
    {
        _hosts.Serve(Three, Frodo);

        var located = await _plans.LocateAsync(Frodo, hint: Three);

        Assert.That(located.Host, Is.EqualTo(Three));
        Assert.That(_hosts.HostsAsked(), Is.EqualTo(new[] { Three }));
    }

    [Test]
    public async Task AnUnknownHintIsNeverCalled()
    {
        _hosts.Serve(Two, Frodo);

        var located = await _plans.LocateAsync(Frodo, hint: "attacker.example");

        Assert.That(located.Host, Is.EqualTo(Two));
        Assert.That(_hosts.HostsAsked(), Does.Not.Contain("attacker.example"));
        Assert.That(_hosts.HostsAsked(), Is.EqualTo(new[] { One, Two }));
    }

    [Test]
    public async Task EveryKnownHostIsAskedUntilOneHasIt()
    {
        _hosts.Serve(Three, Frodo, "veterans");

        var located = await _plans.LocateAsync(Frodo, hint: null);

        Assert.That(located, Is.EqualTo((Three, "veterans", (string?)null)));
        Assert.That(_hosts.HostsAsked(), Is.EqualTo(new[] { One, Two, Three }));
    }

    [Test]
    public async Task TheLastHostSeenIsAskedFirst()
    {
        _hosts.Serve(Three, Frodo);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        _hosts.Requests.Clear();

        await _plans.LocateAsync(Frodo, hint: null);

        Assert.That(_hosts.HostsAsked(), Is.EqualTo(new[] { Three }));
    }

    [Test]
    public async Task NoHostHavingItSaysSo()
    {
        var located = await _plans.LocateAsync(Frodo, hint: null);

        Assert.That(located.Host, Is.Null);
        Assert.That(located.Error, Is.EqualTo($"no known host serves {Frodo}"));
    }

    [Test]
    public async Task AHostThatIsDownIsNamedInTheReason()
    {
        _hosts.Broken[One] = HttpStatusCode.ServiceUnavailable;

        var located = await _plans.LocateAsync(Frodo, hint: null);

        Assert.That(located.Host, Is.Null);
        Assert.That(located.Error, Does.Contain($"{One}: 503"));
    }

    //
    // Applying
    //

    [Test]
    public async Task AGrantIsSetOnItsHostAndApplied()
    {
        _hosts.Serve(Two, Frodo, "free");

        var grant = await _plans.GrantAsync(Frodo, "veterans", "purchase", "pay_123", null);

        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Applied));
        Assert.That(grant.Host, Is.EqualTo(Two));
        Assert.That(grant.AppliedAt, Is.Not.Null);
        Assert.That(_hosts.PlanOn(Two, Frodo), Is.EqualTo("veterans"));
        var put = _hosts.Requests.Single(r => r.Method == "PUT");
        Assert.That(put.Path, Is.EqualTo($"/api/plans/v1/identities/{Frodo}/plan"));
        Assert.That(put.Body, Does.Contain("\"reference\":\"pay_123\""));
    }

    [Test]
    public async Task AGrantSendsWhatThePlanGives()
    {
        _hosts.Serve(Two, Frodo, "free", publicWebPresence: false);

        var grant = await _plans.GrantAsync(Frodo, "veterans", "purchase", "pay_7", null);

        Assert.That(grant.QuotaBytes, Is.EqualTo(1099511627776));
        Assert.That(grant.PublicWebPresence, Is.True);
        var put = _hosts.LastPut();
        Assert.That(put.GetProperty("planId").GetString(), Is.EqualTo("veterans"));
        Assert.That(put.GetProperty("quotaBytes").GetInt64(), Is.EqualTo(1099511627776));
        Assert.That(put.GetProperty("publicWebPresence").GetBoolean(), Is.True);
        Assert.That(put.GetProperty("reference").GetString(), Is.EqualTo("pay_7"));
        Assert.That(_hosts.On(Two, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 1099511627776, true)));
    }

    [Test]
    public async Task AGrantKeepsWhatThePlanGaveWhenItWasMade()
    {
        _hosts.Serve(Two, Frodo);
        var grant = await _plans.GrantAsync(Frodo, "VETERANS", null, null, null);

        await _planStore.UpdateAsync("veterans", new PlanChange(QuotaBytes: 2199023255552));

        Assert.That(grant.PlanId, Is.EqualTo("veterans"), "the plan's own Id, whatever the case asked for");
        Assert.That((await _store.GetAsync(grant.Id))!.QuotaBytes, Is.EqualTo(1099511627776));
        Assert.That(await _plans.ReconcileAsync(), Is.Empty, "the identity has what its grant gave");
    }

    [Test]
    public void AGrantOfAPlanThatDoesNotExistIsRefused()
    {
        _hosts.Serve(One, Frodo);

        var refused = Assert.ThrowsAsync<InvalidPlanGrantRequestException>(() =>
            _plans.GrantAsync(Frodo, "gold", null, null, null));

        Assert.That(refused!.Message, Does.Contain("There is no plan 'gold'"));
        Assert.That(_hosts.Requests, Is.Empty, "no host was called");
    }

    [Test]
    public async Task AGrantFromBeforePlansWereKeptHereSendsThePlanIdAlone()
    {
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        await ForgetWhatThePlanGaveAsync(grant.Id);
        _hosts.Serve(One, Frodo, "free", quotaBytes: 5368709120, publicWebPresence: false);

        Assert.That((await _plans.RetryAsync(grant.Id))!.Status, Is.EqualTo(PlanGrantStatus.Applied));

        var put = _hosts.LastPut();
        Assert.That(put.TryGetProperty("quotaBytes", out _), Is.False);
        Assert.That(put.TryGetProperty("publicWebPresence", out _), Is.False);
        Assert.That(put.TryGetProperty("emailEnabled", out _), Is.False);
        Assert.That(put.TryGetProperty("emailAliasLimit", out _), Is.False);
        Assert.That(_hosts.On(One, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 5368709120, false)),
            "the host keeps the identity's own");
    }

    [Test]
    public async Task APlanTheHostRefusesFails()
    {
        _hosts.Serve(One, Frodo);
        _hosts.RefusesPlans[One] = "quotaBytes must be more than 0";

        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);

        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Failed));
        Assert.That(grant.LastError, Does.Contain("refused the plan"));
        Assert.That(grant.NextAttemptAt, Is.Null, "not retried by itself");
    }

    [Test]
    public async Task AHostThatIsDownLeavesItPendingWithBackoff()
    {
        _hosts.Serve(One, Frodo);
        _hosts.Broken[One] = HttpStatusCode.ServiceUnavailable;

        var first = await _plans.GrantAsync(Frodo, "veterans", null, null, One);

        Assert.That(first.Status, Is.EqualTo(PlanGrantStatus.Pending));
        Assert.That(first.Attempts, Is.EqualTo(1));
        Assert.That(first.NextAttemptAt - _time.Ms, Is.EqualTo(60_000));

        _time.Advance(TimeSpan.FromMinutes(1));
        await _plans.ApplyDueAsync();
        var second = (await _store.GetAsync(first.Id))!;
        Assert.That(second.Attempts, Is.EqualTo(2));
        Assert.That(second.NextAttemptAt - _time.Ms, Is.EqualTo(120_000), "doubles");

        _hosts.Broken.Clear();
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.That(await _plans.ApplyDueAsync(), Is.EqualTo(1));
        Assert.That((await _store.GetAsync(first.Id))!.Status, Is.EqualTo(PlanGrantStatus.Applied));
    }

    [Test]
    public async Task TheBackoffStopsGrowingAtSixHours()
    {
        _hosts.Broken[One] = _hosts.Broken[Two] = _hosts.Broken[Three] = HttpStatusCode.BadGateway;
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        for (var i = 0; i < 15; i++)
        {
            _time.Advance(TimeSpan.FromDays(1));
            await _plans.ApplyDueAsync();
        }

        grant = (await _store.GetAsync(grant.Id))!;
        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Pending), "a paid plan is never given up on");
        Assert.That(grant.NextAttemptAt - _time.Ms, Is.EqualTo((long)TimeSpan.FromHours(6).TotalMilliseconds));
    }

    [Test]
    public async Task AnIdentityOnNoHostStaysPending()
    {
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);

        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Pending));
        Assert.That(grant.LastError, Is.EqualTo($"no known host serves {Frodo}"));
    }

    [Test]
    public async Task AnIdentityThatMovedIsFollowed()
    {
        _hosts.Serve(One, Frodo);
        await _plans.GrantAsync(Frodo, "free", null, null, null);
        _hosts.Forget(One, Frodo);
        _hosts.Serve(Three, Frodo);

        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);

        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Applied));
        Assert.That(grant.Host, Is.EqualTo(Three));
        Assert.That(await _store.GetKnownHostAsync(Frodo), Is.EqualTo(Three));
    }

    [Test]
    public async Task TheSameReferenceIsTheSameGrant()
    {
        _hosts.Serve(One, Frodo);

        var first = await _plans.GrantAsync(Frodo, "veterans", "purchase", "pay_1", null);
        var again = await _plans.GrantAsync(Frodo, "veterans", "purchase", "pay_1", null);

        Assert.That(again.Id, Is.EqualTo(first.Id));
        Assert.That(_hosts.Requests.Count(r => r.Method == "PUT"), Is.EqualTo(1), "not set twice");
        Assert.That(await _store.ListAsync(Frodo, null), Has.Count.EqualTo(1));
    }

    [Test]
    public void AReferenceReusedForAnotherPlanIsRefused()
    {
        _hosts.Serve(One, Frodo);

        Assert.ThrowsAsync<PlanGrantConflictException>(async () =>
        {
            await _plans.GrantAsync(Frodo, "veterans", null, "pay_1", null);
            await _plans.GrantAsync(Frodo, "registered", null, "pay_1", null);
        });
    }

    [Test]
    public async Task RetryTriesAFailedGrantAgain()
    {
        _hosts.Serve(One, Frodo);
        _hosts.RefusesPlans[One] = "no";
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        Assert.That(grant.Status, Is.EqualTo(PlanGrantStatus.Failed));

        _hosts.RefusesPlans.Clear();
        var retried = await _plans.RetryAsync(grant.Id);

        Assert.That(retried!.Status, Is.EqualTo(PlanGrantStatus.Applied));
        Assert.That(await _plans.RetryAsync(grant.Id), Is.Null, "an applied grant is not retried");
    }

    //
    // Reconcile
    //

    [Test]
    public async Task ReconcileSetsBackAPlanTheHostLost()
    {
        _hosts.Serve(Two, Frodo);
        _hosts.Serve(Two, "sam.dotyou.cloud");
        await _plans.GrantAsync(Frodo, "registered", null, null, null);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        await _plans.GrantAsync("sam.dotyou.cloud", "veterans", null, null, null);

        _hosts.Serve(Two, Frodo, "free"); // changed by hand on the host

        var corrected = await _plans.ReconcileAsync();

        Assert.That(corrected, Is.EqualTo(new[] { Frodo }));
        Assert.That(_hosts.PlanOn(Two, Frodo), Is.EqualTo("veterans"), "the latest applied grant, not an older one");
        Assert.That(_hosts.PlanOn(Two, "sam.dotyou.cloud"), Is.EqualTo("veterans"));
    }

    [TestCase(1048576L, true, TestName = "ReconcileSetsBackADriftedQuota")]
    [TestCase(1099511627776L, false, TestName = "ReconcileSetsBackADriftedPublicHomePage")]
    public async Task ReconcileSetsBackWhatThePlanGave(long quotaBytes, bool publicWebPresence)
    {
        _hosts.Serve(Two, Frodo);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);

        _hosts.Serve(Two, Frodo, "veterans", quotaBytes, publicWebPresence); // changed by hand on the host

        Assert.That(await _plans.ReconcileAsync(), Is.EqualTo(new[] { Frodo }));
        Assert.That(_hosts.On(Two, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 1099511627776, true)));
    }

    [Test]
    public async Task ReconcileComparesAHostFromBeforeOdinCore1994ByPlanIdAlone()
    {
        _hosts.Serve(Two, Frodo);
        _hosts.Old.Add(Two);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        _hosts.Requests.Clear();

        Assert.That(await _plans.ReconcileAsync(), Is.Empty, "it does not say its quota, so that is not a drift");
        Assert.That(_hosts.Requests.Count(r => r.Method == "PUT"), Is.Zero);
    }

    [Test]
    public async Task ReconcileComparesAGrantFromBeforePlansWereKeptHereByPlanIdAlone()
    {
        _hosts.Serve(Two, Frodo);
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        await ForgetWhatThePlanGaveAsync(grant.Id);
        _hosts.Serve(Two, Frodo, "veterans", quotaBytes: 5368709120, publicWebPresence: false);

        Assert.That(await _plans.ReconcileAsync(), Is.Empty);

        _hosts.Serve(Two, Frodo, "free", quotaBytes: 5368709120, publicWebPresence: false);
        Assert.That(await _plans.ReconcileAsync(), Is.EqualTo(new[] { Frodo }));
        Assert.That(_hosts.On(Two, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 5368709120, false)));
    }

    [Test]
    public async Task ReconcileLeavesMatchingPlansAlone()
    {
        _hosts.Serve(Two, Frodo);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        _hosts.Requests.Clear();

        Assert.That(await _plans.ReconcileAsync(), Is.Empty);
        Assert.That(_hosts.Requests.Count(r => r.Method == "PUT"), Is.Zero);
    }

    //
    // Email and aliases
    //

    [Test]
    public async Task AGrantSendsItsPlansEmailAndKeepsItWhenThePlanChanges()
    {
        await OfferEmailAsync("veterans", 3);
        _hosts.Serve(Two, Frodo);

        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        await _planStore.UpdateAsync("veterans", new PlanChange(PublicEmail: false, EmailAliases: 9));

        var put = _hosts.LastPut();
        Assert.That(put.GetProperty("emailEnabled").GetBoolean(), Is.True);
        Assert.That(put.GetProperty("emailAliasLimit").GetInt32(), Is.EqualTo(3));
        grant = (await _store.GetAsync(grant.Id))!;
        Assert.That((grant.PublicEmail, grant.EmailAliases), Is.EqualTo(((bool?)true, (int?)3)));
        Assert.That(await _plans.ReconcileAsync(), Is.Empty, "the identity has what its grant gave");
    }

    [TestCase(false, 3, "email off", TestName = "ReconcileSetsBackDriftedEmail")]
    [TestCase(true, 5, "email alias limit 5", TestName = "ReconcileSetsBackADriftedAliasLimit")]
    public async Task ReconcileSetsBackTheEmailThePlanGave(bool emailEnabled, int emailAliasLimit, string drift)
    {
        await OfferEmailAsync("veterans", 3);
        _hosts.Serve(Two, Frodo);
        var grant = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        _hosts.Serve(Two, Frodo, "veterans", 1099511627776, true, emailEnabled, emailAliasLimit); // changed by hand on the host

        var now = (await _plans.LookUpAsync(Frodo, Two)).Identity!;
        Assert.That(PlanService.Drift(grant, Entitlement.Of(grant, []), now), Is.EqualTo(drift));
        Assert.That(await _plans.ReconcileAsync(), Is.EqualTo(new[] { Frodo }));
        Assert.That(_hosts.On(Two, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 1099511627776, true, true, 3)));
    }

    [Test]
    public async Task AHostThatDoesNotAnswerTheEmailValuesIsNotSeenAsDifferent()
    {
        await OfferEmailAsync("veterans", 3);
        _hosts.BeforeEmail.Add(Two);
        _hosts.Serve(Two, Frodo);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        _hosts.Requests.Clear();

        Assert.That(await _plans.ReconcileAsync(), Is.Empty);
        Assert.That(_hosts.Requests.Count(r => r.Method == "PUT"), Is.Zero);

        _hosts.BeforeEmail.Clear(); // odin-core #2427 is released there
        Assert.That(await _plans.ReconcileAsync(), Is.EqualTo(new[] { Frodo }));
        Assert.That(_hosts.On(Two, Frodo), Is.EqualTo(new FakeIdentityHosts.Identity("veterans", 1099511627776, true, true, 3)));
    }

    [Test]
    public async Task EmailAddOnsAreSetOnTheHostAndKeptByTheReconcileUntilTheyEnd()
    {
        _hosts.Serve(Two, Frodo);
        await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        var ends = _time.Ms + 1000;
        await _addOns.AddAsync(Frodo, AddOnKind.PublicEmail, 1, null, ends, null, _time.Ms);
        await _addOns.AddAsync(Frodo, AddOnKind.EmailAliases, 2, null, ends, null, _time.Ms);

        await _plans.ReapplyAsync(Frodo);
        var withThem = _hosts.On(Two, Frodo)!;
        Assert.That((withThem.EmailEnabled, withThem.EmailAliasLimit), Is.EqualTo((true, 2)));
        Assert.That(await _plans.ReconcileAsync(), Is.Empty);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _plans.ExpireAddOnsAsync();
        var without = _hosts.On(Two, Frodo)!;
        Assert.That((without.EmailEnabled, without.EmailAliasLimit), Is.EqualTo((false, 0)));
    }

    [Test]
    public async Task GrantsWithoutTheEmailValuesGetThemFromTheirPlanOnce()
    {
        const string Sam = "sam.dotyou.cloud";
        const string Pippin = "pippin.dotyou.cloud";
        var veterans = await _plans.GrantAsync(Frodo, "veterans", null, null, null);
        var free = await _plans.GrantAsync(Sam, "free", null, null, null);
        var gone = await _plans.GrantAsync(Pippin, "veterans", null, null, null);
        await ExecuteAsync("UPDATE plan_grants SET public_email = NULL, email_aliases = NULL;" +
                           "UPDATE plan_grants SET plan_id = 'VETERANS' WHERE id = @id;", veterans.Id);
        await ExecuteAsync("UPDATE plan_grants SET plan_id = 'retired' WHERE id = @id;", gone.Id);
        await OfferEmailAsync("veterans", 3);

        async Task<(bool?, int?)> EmailOfAsync(PlanGrant grant)
        {
            var now = (await _store.GetAsync(grant.Id))!;
            return (now.PublicEmail, now.EmailAliases);
        }

        Assert.That(await _store.FillEmailAsync(await _planStore.ListAsync()), Is.EqualTo(2));
        await _planStore.UpdateAsync("veterans", new PlanChange(PublicEmail: false, EmailAliases: 9));
        Assert.That(await _store.FillEmailAsync(await _planStore.ListAsync()), Is.Zero, "once");

        Assert.That(await EmailOfAsync(veterans), Is.EqualTo(((bool?)true, (int?)3)));
        Assert.That(await EmailOfAsync(free), Is.EqualTo(((bool?)false, (int?)0)));
        Assert.That(await EmailOfAsync(gone), Is.EqualTo(((bool?)null, (int?)null)), "its plan is not here");
    }

    [TestCase(true, 3, false, 0, true, 3, Description = "The host keeps what the plan gave at sign-up")]
    [TestCase(false, 0, true, 2, true, 2, Description = "A host never told of email gets the plan's")]
    public async Task AGrantForWhatAnIdentityHasTakesNoEmailAway(bool onHost, int aliasesOnHost, bool planEmail,
        int planAliases, bool email, int aliases)
    {
        await _planStore.UpdateAsync("free", new PlanChange(PublicEmail: planEmail, EmailAliases: planAliases));
        _hosts.Serve(One, Frodo, emailEnabled: onHost, emailAliasLimit: aliasesOnHost);

        await _plans.GrantPresentAsync(Frodo, "note", "test");

        Assert.That((_hosts.On(One, Frodo)!.EmailEnabled, _hosts.On(One, Frodo)!.EmailAliasLimit), Is.EqualTo((email, aliases)));
    }

    //
    // Hosts config
    //

    [Test]
    public void HostsMustBeDomainNamesAndNeedTheKey()
    {
        Assert.Throws<InvalidOperationException>(() => new PlanHosts(["https://provisioning.one.example"], "k"));
        Assert.Throws<InvalidOperationException>(() => new PlanHosts([One], ""));
        Assert.DoesNotThrow(() => new PlanHosts([], ""));
        Assert.That(new PlanHosts([" Provisioning.ONE.example ", One], "k").Hosts, Is.EqualTo(new[] { One }));
    }

    //

    private Task<Plan?> OfferEmailAsync(string planId, int aliases) =>
        _planStore.UpdateAsync(planId, new PlanChange(PublicEmail: true, EmailAliases: aliases));

    // Makes the grant look like one made before plans were kept here, without what the plan gave
    private Task ForgetWhatThePlanGaveAsync(long grantId) => ExecuteAsync(
        "UPDATE plan_grants SET quota_bytes = NULL, public_web_presence = NULL, public_email = NULL, " +
        "email_aliases = NULL WHERE id = @id;", grantId);

    private async Task ExecuteAsync(string sql, long grantId)
    {
        await using var connection = new SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@id", grantId);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        public long Ms => _now.ToUnixTimeMilliseconds();

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}

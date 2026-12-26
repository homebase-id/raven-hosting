namespace Homebase.SignupGuard.Tests;

public class SettingsAndAlertTests : GuardTestBase
{
    private List<string> Alerts(string name) =>
        Logged.Copy().Where(l => l.StartsWith($"SIGNUP_GUARD_ALERT event={name}")).ToList();

    [Test]
    public async Task ANewGuardWatchesAndSaysItIsNotSetUp()
    {
        Assert.That((await Guard.GetSettingsAsync()).Mode, Is.EqualTo(GuardMode.WatchOnly));
        Assert.That(await Given(3, Scattered), Is.EqualTo(3));
        Assert.That(Alerts("not_configured"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ItCannotBeOnWithALimitMissing()
    {
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Set(High with { NetworkPerDay = null }));
        await Set(High);
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Set(High with { DailyCap = null }));
        Assert.That((await Guard.GetSettingsAsync()).Limits, Is.EqualTo(High), "nothing of a refused change is kept");
    }

    [Test]
    public async Task ACodeIsRequiredUntilAServerIsMadeAnException()
    {
        await Guard.SetCodeRequiredAsync(" CreateMe.EU.example ", required: false, "frodo.example");
        Assert.That(await Guard.IsCodeRequiredAsync("createme.eu.example"), Is.False);
        Assert.That(await Guard.IsCodeRequiredAsync("createme.na.example"), Is.True, "each server has its own");
        Assert.That(await Guard.ServersAsync(), Does.Contain("createme.eu.example"));
        Assert.That(Logged.Lines, Does.Contain("SIGNUP_GUARD_ALERT event=limit_changed limit=code_optional_servers old=none new=1_listed by=frodo.example added=createme.eu.example"));
        Assert.That(await Guard.SetCodeRequiredAsync("createme.eu.example", required: false, "frodo.example"), Is.Empty, "it is already");

        await Guard.SetCodeRequiredAsync("createme.eu.example", required: true, "frodo.example");
        Assert.That(await Guard.IsCodeRequiredAsync("createme.eu.example"), Is.True);
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Guard.SetCodeRequiredAsync("not a name", required: false, "frodo.example"));
    }

    [Test]
    public void ALimitMustBeAboveZero() =>
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Set(High with { DailyCap = 0 }));

    [TestCase("nonsense")]
    [TestCase("0.0.0.0/0")]
    [TestCase("20.0.0.0/8")]
    [TestCase("::/0")]
    [TestCase("203.0.113/24")]
    [TestCase("203.0.113")]
    [TestCase("010.0.0.1")]
    public void ATrustedRangeMustBeARangeAndNotTooWide(string range) =>
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Set(High, trusted: [range]));

    [Test]
    public async Task SettingsAndCountsSurviveARestart()
    {
        await Set(High with { DailyCap = 2 }, trusted: ["20.0.0.0/24", "2a00:1::1"]);
        await Request("20.0.0.1");
        var restarted = NewGuard();
        Assert.That((await restarted.GetSettingsAsync()).TrustedIps, Is.EqualTo(new[] { "20.0.0.0/24", "2a00:1::/64" }));
        Assert.That((await restarted.UseOfLimitsAsync())[0].Used, Is.EqualTo(1));
    }

    [Test]
    public async Task AChangeIsNotedAndLoggedWithWhoMadeIt()
    {
        await Set(High);
        await Set(High with { DailyCap = 50 }, GuardMode.WatchOnly);
        var newest = (await Guard.ChangesAsync()).Take(2).ToList();
        Assert.That(newest.Select(c => (c.Setting, c.OldValue, c.NewValue, c.ChangedBy)), Is.EquivalentTo(new[]
        {
            ("daily_cap", "1000", "50", "frodo.example"),
            ("mode", "on", "watch_only", "frodo.example"),
        }));
        Assert.That(Logged.Lines, Does.Contain("SIGNUP_GUARD_ALERT event=limit_changed limit=daily_cap old=1000 new=50 by=frodo.example"));
        Assert.That(Logged.Lines, Does.Contain("SIGNUP_GUARD_ALERT event=mode_changed mode=watch_only by=frodo.example"));

        var before = Logged.Lines.Count;
        await Set(High with { DailyCap = 50 }, GuardMode.WatchOnly);
        Assert.That(Logged.Lines, Has.Count.EqualTo(before), "saving the same again changes nothing");
    }

    [Test]
    public async Task AnAlertSaysHowLongAListIsNotWhatIsInIt()
    {
        await Set(High, trusted: ["20.0.0.0/24"]);
        await Set(High, trusted: ["20.0.0.0/24", "30.0.0.1"]);
        Assert.That(Logged.Lines, Does.Contain("SIGNUP_GUARD_ALERT event=limit_changed limit=trusted_ips old=1_listed new=2_listed by=frodo.example"));
        Assert.That(Logged.Copy(), Has.None.Contain("30.0.0.1"));
    }

    [Test]
    public async Task ACapThatFillsAgainOnceTheGuardIsOnAlertsAgain()
    {
        var limits = High with { DailyCap = 10, IpPerDay = 2 };
        await Set(High with { DailyCap = 10 }, GuardMode.WatchOnly);
        await Given(12, _ => "20.0.0.1");
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(1));
        await Set(limits);
        await Given(8, i => Scattered(i + 300));
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ACapLoweredToWhatWasAlreadyGivenAlertsAtOnce()
    {
        await Set(High);
        await Given(10, Scattered);
        await Set(High with { DailyCap = 5 });
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(1));
        await Request("30.0.0.1");
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ARaisedCapAlertsAgainWhenItFillsToo()
    {
        await Set(High with { DailyCap = 2 });
        await Given(2, Scattered);
        await Set(High with { DailyCap = 4 });
        await Given(2, i => Scattered(i + 10));
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task HalfAndFullCapsAreEachLoggedOnceADay()
    {
        Guard.UseNetworks(NetworkList.Read(new StringReader("20.0.0.0\t20.0.255.255\t64500\tUS\tISP\n")));
        await Set(High with { DailyCap = 4 });
        await Given(10, Scattered, Na);
        Assert.That(Alerts("daily_cap_half"), Is.EqualTo(new[]
        {
            $"SIGNUP_GUARD_ALERT event=daily_cap_half count=2 cap=4 region={Na}:2 top_network=AS64500:2 top_network_name=\"ISP (AS64500)\" top_network_count=2",
        }));
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(1));

        Time.Now += TimeSpan.FromDays(1);
        await Given(10, Scattered);
        Assert.That(Alerts("daily_cap_full"), Has.Count.EqualTo(2));
    }

    [Test]
    public async Task ALoadBalancersAddressInPlaceOfTheVisitorsIsLogged()
    {
        await Set(High);
        await Request("20.0.0.1");
        Assert.That(Alerts("visitor_ip_private"), Is.Empty);
        await Request("10.1.1.21");
        await Request("10.1.1.21");
        Assert.That(Alerts("visitor_ip_private"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnOldNetworkListIsLoggedOnceADay()
    {
        await Guard.AlertAsync("network_list_stale", [], TimeSpan.FromDays(1));
        await NewGuard().AlertAsync("network_list_stale", [], TimeSpan.FromDays(1));
        Assert.That(Alerts("network_list_stale"), Has.Count.EqualTo(1), "a restart does not repeat it");
    }

    private sealed class Recipient(Func<GuardAlert, Task> send) : IGuardAlertRecipient
    {
        public Task SendAsync(GuardAlert alert, CancellationToken cancellationToken) => send(alert);
    }

    [Test]
    public async Task EveryRecipientGetsAnAlertThoughAnotherFailsOrHangs()
    {
        var got = new TaskCompletionSource<GuardAlert>();
        var guard = NewGuard(
            new Recipient(_ => throw new InvalidOperationException("chat is down")),
            new Recipient(_ => new TaskCompletionSource().Task),
            new Recipient(alert =>
            {
                got.TrySetResult(alert);
                return Task.CompletedTask;
            }));

        // Not held up by the one that hangs
        var result = await guard.RequestAsync(new SignupRequest("sam.example", "20.0.0.1", Eu))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.That(result.Answer, Is.EqualTo(GuardAnswer.Pass));
        Assert.That((await got.Task.WaitAsync(TimeSpan.FromSeconds(10))).Event, Is.EqualTo("not_configured"));
        Assert.That(Alerts("not_configured"), Has.Count.EqualTo(1), "and it is in the log");
    }

    [Test]
    public async Task OldRecordsAreDeleted()
    {
        await Set(High with { IpPerDay = 1, IpPer30Days = 1 });
        await Given(2, _ => "20.0.0.1");
        Time.Now += TimeSpan.FromDays(89);
        await Guard.DeleteOldAsync();
        Assert.That(await Rows("signup_guard_passes") + await Rows("signup_guard_refusals"), Is.EqualTo(2));
        Time.Now += TimeSpan.FromDays(1);
        await Guard.DeleteOldAsync();
        Assert.That(await Rows("signup_guard_passes") + await Rows("signup_guard_refusals"), Is.Zero);
        Assert.That(await Guard.ChangesAsync(), Is.Not.Empty, "who changed what is kept");
    }

    private async Task<long> Rows(string table)
    {
        await using var connection = await new GuardDatabase(Path).OpenAsync();
        return await connection.ScalarAsync($"SELECT COUNT(*) FROM {table};");
    }
}

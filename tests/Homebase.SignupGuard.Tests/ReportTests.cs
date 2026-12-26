using Homebase.SignupGuard.Chat;

namespace Homebase.SignupGuard.Tests;

public class ReportTests : GuardTestBase
{
    // A Tuesday
    private static readonly DateTimeOffset Tuesday = new(2026, 1, 6, 0, 0, 0, TimeSpan.Zero);

    private List<string> Reports(string name) =>
        Logged.Copy().Where(l => l.StartsWith($"SIGNUP_GUARD_REPORT event={name}")).ToList();

    private int _made;

    private async Task Make(int count, string server = Eu)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.That(await Guard.UseAsync(null, $"new{_made++}.example", server), Is.True);
        }
    }

    [SetUp]
    public async Task Start()
    {
        _made = 0;
        Time.Now = Tuesday.AddHours(10);
        await Set(High, GuardMode.WatchOnly, uncounted: ["test.example"]);
    }

    [Test]
    public async Task EachDayIsSummedUpOnceTheDayAfter()
    {
        await Make(2);
        Time.Now = Tuesday.AddHours(23.9);
        await Make(1, Na);
        await Make(4, "test.example");
        Time.Now = Tuesday.AddDays(1).AddHours(12.9);
        await Make(5);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary"), Is.Empty, "not before its time");

        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Time.Now = Time.Now.AddHours(1);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary"), Is.EqualTo(new[]
        {
            $"SIGNUP_GUARD_REPORT event=daily_summary status=ok problems=none mode=watch_only new=3 before=0 region={Eu}:2,{Na}:1 over_limit=0",
        }));

        Time.Now = Tuesday.AddDays(2).AddHours(20);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary")[1], Does.Contain("new=5 before=3"), "late, when the service was down at its time");
    }

    [Test]
    public async Task TheDaysSummarySaysWhatNeedsALook()
    {
        await Set(High with { DailyCap = null }, GuardMode.WatchOnly);
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync(["network_list_stale"]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("status=check problems=network_list_stale,limits_not_set"));
    }

    [Test]
    public async Task AProblemIsInTheSummaryOfItsDayWhateverHappenedSince()
    {
        await Set(High with { DailyCap = 2 });
        await Given(2, Scattered);
        await Set(High);
        await Request("10.0.0.1");
        Time.Now = Tuesday.AddDays(1).AddHours(9);
        await Request("10.0.0.1", "second.example");
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("problems=daily_cap_full,visitor_ip_private "));
        Time.Now = Tuesday.AddDays(2).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary")[1], Does.Contain("problems=visitor_ip_private "), "its alert was held back that day");
        Time.Now = Tuesday.AddDays(3).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary")[2], Does.Contain("status=ok"));
    }

    [Test]
    public async Task VisitorsTurnedAwayWhenThePageLoadsAreInTheSummary()
    {
        await Set(High with { IpPerDay = 1 });
        await Request("20.0.0.1");
        for (var i = 0; i < 3; i++)
        {
            Assert.That(await Guard.CheckAsync("20.0.0.1", Eu), Is.Not.EqualTo(GuardAnswer.Pass));
        }
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("over_limit=3"));
    }

    [Test]
    public async Task ACapThatStaysFullIsInTheNextDaysSummaryThoughNobodyAskedAgain()
    {
        await Set(High with { DailyCap = 2 });
        Time.Now = Tuesday.AddHours(23);
        await Given(2, Scattered);
        Time.Now = Tuesday.AddDays(1).AddHours(2);
        await Guard.ReportAsync([]);
        Time.Now = Tuesday.AddDays(2).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("problems=daily_cap_full "));
    }

    [Test]
    public async Task AnotherTryThatFailsDoesNotTakeAnIdentityAway()
    {
        var pass = (await Request("20.0.0.1")).PassId;
        await Guard.UseAsync(pass, "sam.example", Eu);
        await Guard.UseAsync(null, "sam.example", Eu);
        await Guard.UndoUseAsync(null, "sam.example", Eu);
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("new=1 "));
    }

    [Test]
    public async Task AServerThatIsPutOnTheTestListLaterIsLeftOut()
    {
        await Make(12, Na);
        await Make(3);
        await Set(High, GuardMode.WatchOnly, uncounted: [Na]);
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain($"new=3 before=0 region={Eu}:3 "));
        Assert.That(Reports("milestone"), Is.Empty);
    }

    [Test]
    public async Task SignupsOverALimitAreInTheSummary()
    {
        await Set(High with { IpPerDay = 1 });
        await Given(4, _ => "20.0.0.1");
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("mode=on").And.Contain("over_limit=3"));
    }

    [Test]
    public async Task ASignupThatFailedOrWasTriedTwiceIsNotCountedTwice()
    {
        await Guard.UseAsync(null, "sam.example", Eu);
        await Guard.UndoUseAsync(null, "sam.example", Eu);
        await Guard.UseAsync(null, "pippin.example", Eu);
        await Guard.UseAsync(null, "pippin.example", Eu);
        await Set(High);
        Assert.That(await Guard.UseAsync(null, "refused.example", Eu), Is.False);
        Time.Now = Tuesday.AddDays(1).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("daily_summary").Single(), Does.Contain("new=1 "));
    }

    [Test]
    public async Task EachWholeWeekIsSummedUpOnTheMondayAfter()
    {
        await Guard.ReportAsync([]);
        Assert.That(Reports("weekly_summary"), Is.Empty, "it has not seen last week");
        await Make(2);
        Time.Now = Tuesday.AddDays(3);
        await Make(4);
        Time.Now = Tuesday.AddDays(6).AddHours(13);
        await Guard.ReportAsync([]);
        await Guard.ReportAsync([]);
        Assert.That(Reports("weekly_summary").Single(),
            Does.Contain("new=6 before=0").And.Contain("busiest_day=2026-01-09 busiest_day_new=4"));
        Time.Now = Tuesday.AddDays(13).AddHours(13);
        await Guard.ReportAsync([]);
        Assert.That(Reports("weekly_summary")[1], Does.Contain("new=0 before=6").And.Contain("busiest_day=none"));
    }

    [Test]
    public async Task AMilestoneIsSaidOnceAlsoWhenOldRecordsAreGone()
    {
        await Make(9);
        await Guard.ReportAsync([]);
        Assert.That(Reports("milestone"), Is.Empty);
        await Make(2);
        await Guard.ReportAsync([]);
        await Guard.ReportAsync([]);
        Assert.That(Reports("milestone"), Is.EqualTo(new[] { "SIGNUP_GUARD_REPORT event=milestone reached=10 total=11" }));

        Time.Now += SignupGuardService.Retention + TimeSpan.FromDays(1);
        await Guard.DeleteOldAsync();
        await Guard.DeleteOldAsync();
        await Make(14);
        await Guard.ReportAsync([]);
        Assert.That(Reports("milestone")[1], Does.Contain("reached=25 total=25"));
    }

    [Test]
    public void TheyReadWellInChat()
    {
        Assert.That(ChatAlertText.For(new GuardAlert("daily_summary",
            [("status", "ok"), ("problems", "none"), ("mode", "on"), ("new", "42"), ("before", "35"), ("region", "eu:30,na:12"), ("over_limit", "3")])),
            Is.EqualTo("✅ **All is well**\nYesterday: **42 new identities**, the day before 35. By server: eu 30, na 12. Over a limit: 3."));
        Assert.That(ChatAlertText.For(new GuardAlert("daily_summary",
            [("status", "check"), ("problems", "limits_not_set,chat_connection_ending"), ("mode", "watch_only"), ("new", "1"), ("before", "0"), ("region", "none"), ("over_limit", "0")])),
            Is.EqualTo("⚠️ **Needs a look:** limits are not set, the chat connection ends soon\nYesterday: **1 new identity**, the day before 0. Over a limit: 0.\nRefusing sign-ups is off: nobody is turned away, sign-ups are only counted."));
        Assert.That(ChatAlertText.For(new GuardAlert("milestone", [("reached", "100"), ("total", "103")])), Does.Contain("**100 new identities**"));
    }
}

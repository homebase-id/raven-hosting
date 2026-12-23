namespace Homebase.SignupGuard.Tests;

public class PassTests : GuardTestBase
{
    [SetUp]
    public Task TurnOn() => Set(High);

    [Test]
    public async Task APassWorksOnceForItsOwnName()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(await Guard.UseAsync(pass, "pippin.example"), Is.False);
        Assert.That(await Guard.UseAsync(pass, " Sam.example "), Is.True);
        Assert.That(await Guard.UseAsync(pass, "sam.example"), Is.False);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("made-up")]
    public async Task NoPassNoIdentity(string? pass)
    {
        Assert.That(await Guard.ValidateAsync(pass, "sam.example"), Is.False);
        Assert.That(await Guard.UseAsync(pass, "sam.example"), Is.False);
    }

    [Test]
    public async Task ValidatingUsesNothingAndHoldsForItsOwnNameUntilUsedOrExpired()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(await Guard.ValidateAsync(pass, "pippin.example"), Is.False);
        Assert.That(await Guard.ValidateAsync(pass, " Sam.example "), Is.True);
        Assert.That(await Guard.UseAsync(pass, "sam.example"), Is.True);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example"), Is.False);
        await Guard.UndoUseAsync(pass);
        Time.Now += SignupGuardService.PassLifetime;
        Assert.That(await Guard.ValidateAsync(pass, "sam.example"), Is.False);
    }

    [Test]
    public async Task APassUsedTwiceAtOnceWorksOnce()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        var used = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Guard.UseAsync(pass, "sam.example"))));
        Assert.That(used.Count(u => u), Is.EqualTo(1));
    }

    [Test]
    public async Task APassGivenBackWorksAgain()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        await Guard.UseAsync(pass, "sam.example");
        await Guard.UndoUseAsync(pass);
        await Guard.UndoUseAsync(null);
        Assert.That(await Guard.UseAsync(pass, "sam.example"), Is.True);
    }

    [TestCase(false, 1)]
    [TestCase(true, 24 * 7)]
    public async Task APassRunsOut(bool ownDomain, int hours)
    {
        var pass = (await Request("20.0.0.1", ownDomain: ownDomain)).PassId!;
        Time.Now += TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(1);
        Assert.That((await Request("20.0.0.1", passId: pass)).PassId, Is.EqualTo(pass));
        Time.Now += TimeSpan.FromMinutes(1);
        Assert.That(await Guard.UseAsync(pass, "sam.example"), Is.False);
        Assert.That((await Request("20.0.0.1", passId: pass)).PassId, Is.Not.EqualTo(pass));
    }

    [Test]
    public async Task AskingAgainGivesTheSamePassEvenOverTheLimit()
    {
        await Set(High with { DailyCap = 1 });
        var first = await Request("20.0.0.1");
        Assert.That(await Request("20.0.0.9", passId: first.PassId), Is.EqualTo(first));
        Assert.That((await Request("20.0.0.1", "pippin.example", passId: first.PassId)).Answer, Is.EqualTo(GuardAnswer.Busy),
            "another name needs another pass");
    }

    [Test]
    public async Task SomeoneWithAGoodPassIsToldTheyCanGoOnOverTheLimit()
    {
        await Set(High with { IpPerDay = 1 });
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu), Is.EqualTo(GuardAnswer.TryLater));
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu, "made-up"), Is.EqualTo(GuardAnswer.TryLater));
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu, pass), Is.EqualTo(GuardAnswer.Pass));
        await Guard.UseAsync(pass, "sam.example");
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu, pass), Is.EqualTo(GuardAnswer.TryLater));
    }

    [Test]
    public async Task AnUnfinishedSignupStillCounts()
    {
        await Set(High with { DailyCap = 1 });
        await Request("20.0.0.1");
        Time.Now += TimeSpan.FromHours(2);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
    }

    [Test]
    public async Task InWatchOnlyNoPassIsNeeded()
    {
        await Set(High, GuardMode.WatchOnly);
        Assert.That(await Guard.ValidateAsync(null, "sam.example"), Is.True);
        Assert.That(await Guard.UseAsync(null, "sam.example"), Is.True);
    }
}

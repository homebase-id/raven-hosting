namespace Homebase.SignupGuard.Tests;

public class ResetTests : GuardTestBase
{
    [Test]
    public async Task AResetLimitCountsFromZeroAndOnlyThatOne()
    {
        await Set(High with { DailyCap = 3, IpPerDay = 2 });
        await Given(2, _ => "20.0.0.1");
        Assert.That(await Given(1, _ => "20.0.0.1"), Is.Zero);
        Assert.That(await Guard.ResetLimitAsync("ip_per_day", "frodo.example"), Is.EqualTo(2));
        Time.Now += TimeSpan.FromMinutes(1);
        Assert.That(await Given(2, _ => "20.0.0.1"), Is.EqualTo(1), "the daily cap still counts all three");
        await Guard.ResetLimitAsync("daily_cap", "frodo.example");
        Time.Now += TimeSpan.FromMinutes(1);
        Assert.That(await Given(5, Scattered), Is.EqualTo(3));
        Assert.That((await Guard.UseOfLimitsAsync()).Single(u => u.Name == "daily_cap").Used, Is.EqualTo(3));
    }

    [Test]
    public async Task AResetCapAlertsAgainWhenItFills()
    {
        await Set(High with { DailyCap = 2 });
        await Given(2, Scattered);
        await Guard.ResetLimitAsync("daily_cap", "frodo.example");
        Time.Now += TimeSpan.FromMinutes(1);
        await Given(2, i => Scattered(i + 10));
        Assert.That(Logged.Copy().Count(l => l.Contains("event=daily_cap_full")), Is.EqualTo(2));
    }

    [TestCase("20.0.0.1", "20.0.0.1", "20.0.0.9")]
    [TestCase("20.0.0.1", "20.0.0.0/28", "20.0.0.99")]
    [TestCase("2a00:1:2:3::1", "2a00:1:2:3::77", "2a00:1:2:4::1")]
    public async Task AClearedAddressMayGoOnAndNobodyElse(string ip, string cleared, string other)
    {
        await Set(High with { IpPerDay = 1, DailyCap = 10 });
        await Given(1, _ => ip);
        await Given(1, _ => other);
        Assert.That(await Guard.ClearAddressesAsync(cleared, "frodo.example"), Is.EqualTo(1));
        Assert.That(await Given(2, _ => ip), Is.EqualTo(1), "and the next one counts again");
        Assert.That(await Given(1, _ => other), Is.Zero);
        Assert.That((await Guard.UseOfLimitsAsync()).Single(u => u.Name == "daily_cap").Used, Is.EqualTo(3), "the caps count all");
    }

    [Test]
    public async Task WhatWasResetStaysSoWhenPassesAreJudgedAgain()
    {
        await Set(High with { IpPerDay = 1, DailyCap = 2 });
        await Given(1, _ => "20.0.0.1");
        await Guard.ClearAddressesAsync("20.0.0.1", "frodo.example");
        await Given(1, _ => "20.0.0.1");
        await Guard.ResetLimitAsync("daily_cap", "frodo.example");
        Time.Now += TimeSpan.FromMinutes(1);
        await Set(High with { IpPerDay = 1, DailyCap = 2 }, GuardMode.WatchOnly);
        await Set(High with { IpPerDay = 1, DailyCap = 2 });
        Assert.That(await Given(3, Scattered), Is.EqualTo(2));
    }

    [Test]
    public async Task SignupsThatWaitedForAResetCountAfterIt()
    {
        await Set(High with { DailyCap = 2 });
        await Given(2, Scattered);
        await using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path}");
        await other.OpenAsync();
        var holding = other.BeginTransaction();
        var reset = Task.Run(() => Guard.ResetLimitAsync("daily_cap", "frodo.example"));
        await Task.Delay(300);
        var waiting = Enumerable.Range(0, 10).Select(i => Task.Run(() => Request(Scattered(i + 50), $"wait{i}.example"))).ToArray();
        await Task.Delay(300);
        // The clock moves on while they wait, once for the reset and once for them
        Time.Step = TimeSpan.FromMilliseconds(1);
        await holding.RollbackAsync();
        await reset;
        Assert.That((await Task.WhenAll(waiting)).Count(r => r.Answer == GuardAnswer.Pass), Is.EqualTo(2));
    }

    [Test]
    public async Task PassesSavedUpBeforeAResetAreStillHeldToTheLimitWhenTheGuardIsTurnedOn()
    {
        var limits = High with { DailyCap = 3 };
        await Set(limits, GuardMode.WatchOnly);
        var passes = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            passes.Add((await Request(Scattered(i), $"saved{i}.example", ownDomain: true)).PassId!);
        }
        await Guard.ResetLimitAsync("daily_cap", "frodo.example");
        Time.Now += TimeSpan.FromMinutes(1);
        await Set(limits);
        var good = 0;
        for (var i = 0; i < 20; i++)
        {
            good += await Guard.UseAsync(passes[i], $"saved{i}.example", Eu) ? 1 : 0;
        }
        Assert.That(good, Is.EqualTo(3));
        Assert.That(await Given(5, i => Scattered(i + 100)), Is.EqualTo(3), "and the reset still gives the whole cap");
    }

    [Test]
    public async Task PassesSavedUpByAClearedAddressAreStillHeldToTheLimitWhenTheGuardIsTurnedOn()
    {
        var limits = High with { IpPerDay = 2 };
        await Set(limits, GuardMode.WatchOnly);
        var passes = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            passes.Add((await Request("20.0.0.1", $"saved{i}.example", ownDomain: true)).PassId!);
        }
        Assert.That(await Guard.ClearAddressesAsync("20.0.0.0/24", "frodo.example"), Is.EqualTo(20));
        await Set(limits);
        var good = 0;
        for (var i = 0; i < 20; i++)
        {
            good += await Guard.UseAsync(passes[i], $"saved{i}.example", Eu) ? 1 : 0;
        }
        Assert.That(good, Is.EqualTo(2));
        Assert.That(await Given(5, _ => "20.0.0.1"), Is.EqualTo(2), "and clearing it still gives the whole limit");
    }

    [Test]
    public async Task AClearedAddressIsDeletedWithTheRest()
    {
        await Set(High);
        await Given(1, _ => "20.0.0.1");
        await Guard.ClearAddressesAsync("20.0.0.1", "frodo.example");
        Time.Now += SignupGuardService.Retention + TimeSpan.FromDays(1);
        await Guard.DeleteOldAsync();
        Assert.That((await Guard.ChangesAsync()).Single(c => c.Setting == "reset addresses").OldValue, Is.EqualTo("deleted"));
    }

    [Test]
    public async Task ItIsNotedWhoDidItAndTheAlertHasNoAddress()
    {
        await Set(High);
        await Given(1, _ => "20.0.0.1");
        await Guard.ClearAddressesAsync("20.0.0.1", "frodo.example");
        await Guard.ClearAddressesAsync("20.0.0.1", "frodo.example");
        Assert.That((await Guard.ChangesAsync()).Count(c => c is { Setting: "reset addresses", OldValue: "20.0.0.1", ChangedBy: "frodo.example" }), Is.EqualTo(1));
        Assert.That(Logged.Copy(), Does.Contain("SIGNUP_GUARD_ALERT event=limit_reset limit=addresses by=frodo.example").And.None.Contain("20.0.0.1"));
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Guard.ResetLimitAsync("nothing", "frodo.example"));
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Guard.ClearAddressesAsync("0.0.0.0/0", "frodo.example"));
    }
}

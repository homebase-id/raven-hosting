namespace Homebase.SignupGuard.Tests;

public class LimitTests : GuardTestBase
{
    [Test]
    public async Task HourlyCapStopsABurstAndOpensAnHourLater()
    {
        await Set(High with { HourlyCap = 3 });
        Assert.That(await Given(10, Scattered), Is.EqualTo(3));
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));

        Time.Now += TimeSpan.FromMinutes(59);
        Assert.That(await Given(1, Scattered), Is.Zero);
        Time.Now += TimeSpan.FromMinutes(1);
        Assert.That(await Given(10, Scattered), Is.EqualTo(3));
    }

    [Test]
    public async Task DailyCapHoldsAcrossHoursAndMidnight()
    {
        await Set(High with { DailyCap = 5, HourlyCap = 3 });
        var given = 0;
        for (var hour = 0; hour < 24; hour++)
        {
            given += await Given(5, Scattered);
            Time.Now += TimeSpan.FromHours(1);
        }

        Assert.That(given, Is.EqualTo(5));
        Assert.That(await Given(5, Scattered), Is.EqualTo(3), "the first hour's passes are now a day old");
    }

    [Test]
    public async Task TheCapsAreOneTotalForEveryServer()
    {
        await Set(High with { DailyCap = 4 });
        Assert.That(await Given(3, Scattered, Eu), Is.EqualTo(3));
        Assert.That(await Given(3, Scattered, Na), Is.EqualTo(1));
    }

    [Test]
    public async Task SignupsAtTheSameMomentCannotPassTheCap()
    {
        await Set(High with { DailyCap = 10 });
        var other = NewGuard();
        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() =>
            (i % 2 == 0 ? Guard : other).RequestAsync(new SignupRequest("sam.example", Scattered(i), Eu)))));
        Assert.That(results.Count(r => r.Answer == GuardAnswer.Pass), Is.EqualTo(10));
    }

    [Test]
    public async Task OneAddressIsStoppedForTheDay()
    {
        await Set(High with { IpPerDay = 2 });
        Assert.That(await Given(5, _ => "20.0.0.1"), Is.EqualTo(2));
        Assert.That((await Request("20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.TryLater));
        Assert.That((await Request("::ffff:20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.TryLater), "the same address, as IPv6");
        Assert.That((await Request("20.0.0.2")).Answer, Is.EqualTo(GuardAnswer.Pass));

        Time.Now += TimeSpan.FromDays(1);
        Assert.That((await Request("20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task OneAddressIsStoppedForTheMonth()
    {
        await Set(High with { IpPerDay = 1, IpPer30Days = 3 });
        var given = 0;
        for (var day = 0; day < 30; day++)
        {
            given += await Given(2, _ => "20.0.0.1");
            Time.Now += TimeSpan.FromDays(1);
        }
        Assert.That(given, Is.EqualTo(3));
        Assert.That((await Request("20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass), "the first is 30 days old");
    }

    [Test]
    public async Task NeighbouringAddressesAreOneSubnet()
    {
        await Set(High with { SubnetPerDay = 3 });
        Assert.That(await Given(10, i => $"20.0.0.{i}"), Is.EqualTo(3));
        Assert.That((await Request("20.0.0.200")).Answer, Is.EqualTo(GuardAnswer.Busy));
        Assert.That((await Request("20.0.1.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task AnIPv6BlockIsOneAddress()
    {
        await Set(High with { IpPerDay = 2, SubnetPerDay = 4 });
        Assert.That(await Given(5, i => $"2a00:1:2:3::{i + 1:x}"), Is.EqualTo(2), "one /64");
        Assert.That((await Request("2a00:1:2:3:ffff::1")).Answer, Is.EqualTo(GuardAnswer.TryLater));
        Assert.That(await Given(10, i => $"2a00:1:2:{i + 10:x}::1"), Is.EqualTo(2), "the rest of the /48");
        Assert.That((await Request("2a00:1:3::1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task OneNetworkIsStoppedHoweverScatteredItsAddresses()
    {
        Guard.UseNetworks(NetworkList.Read(new StringReader(
            "20.0.0.0\t20.255.255.255\t64500\tUS\tHOSTING\n30.0.0.0\t30.0.0.255\t64501\tUS\tOTHER\n")));
        await Set(High with { NetworkPerDay = 3 });
        Assert.That(await Given(10, Scattered), Is.EqualTo(3));
        Assert.That((await Request("20.200.1.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
        Assert.That(await Given(5, i => $"40.{i}.0.1"), Is.EqualTo(5), "nobody's addresses are not one network");
    }

    [Test]
    public async Task WithoutANetworkListTheOtherLimitsStillHold()
    {
        await Set(High with { NetworkPerDay = 1, DailyCap = 5 });
        Assert.That(await Given(10, Scattered), Is.EqualTo(5));
    }

    [Test]
    public async Task ATrustedIPv6AddressIsEveryoneAtThatPlace()
    {
        await Set(High with { IpPerDay = 1 }, trusted: ["2a00:1:2:3::10"]);
        Assert.That(await Given(3, i => $"2a00:1:2:3::{i + 20}"), Is.EqualTo(3));
        Assert.That(await Given(3, i => $"2a00:1:2:4::{i + 20}"), Is.EqualTo(1));
    }

    [Test]
    public async Task TrustedAddressesSkipTheirOwnLimitsButNeverTheCaps()
    {
        await Set(High with { IpPerDay = 1, IpPer30Days = 1, SubnetPerDay = 1, DailyCap = 5 }, trusted: ["20.0.0.0/24"]);
        Assert.That(await Given(10, _ => "20.0.0.1"), Is.EqualTo(5));
    }

    [Test]
    public async Task TrustedSignupsDoNotUseUpTheirNetworksShare()
    {
        Guard.UseNetworks(NetworkList.Read(new StringReader("20.0.0.0\t20.255.255.255\t64500\tUS\tISP\n")));
        await Set(High with { NetworkPerDay = 2 }, trusted: ["20.0.0.1"]);
        Assert.That(await Given(5, _ => "20.0.0.1"), Is.EqualTo(5));
        Assert.That(await Given(5, i => $"20.0.{i + 1}.1"), Is.EqualTo(2));
    }

    [Test]
    public async Task TestServersAreNeitherStoppedNorCounted()
    {
        await Set(High with { DailyCap = 2 }, uncounted: ["bleeding.example"]);
        Assert.That(await Given(5, Scattered, "Bleeding.example"), Is.EqualTo(5));
        Assert.That(await Given(5, Scattered), Is.EqualTo(2));
        Assert.That(await Guard.CheckAsync("20.0.0.1", "bleeding.example"), Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task WatchOnlyRefusesNobodyButSaysWhoItWouldHave()
    {
        await Set(High with { IpPerDay = 2 }, GuardMode.WatchOnly);
        Assert.That(await Given(5, _ => "20.0.0.1"), Is.EqualTo(5));
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu), Is.EqualTo(GuardAnswer.Pass));

        var use = (await Guard.UseOfLimitsAsync()).Single(u => u.Name == "ip_per_day");
        Assert.That(use, Is.EqualTo(new LimitUse("ip_per_day", 5, "20.0.0.1", 3)));
    }

    [Test]
    public async Task RefusalsAreCountedButDoNotCountAgainstTheLimits()
    {
        await Set(High with { IpPerDay = 2 });
        await Given(12, _ => "20.0.0.1");
        var use = await Guard.UseOfLimitsAsync();
        Assert.That(use.Single(u => u.Name == "ip_per_day"), Is.EqualTo(new LimitUse("ip_per_day", 2, "20.0.0.1", 10)));
        Assert.That(use.Single(u => u.Name == "daily_cap").Used, Is.EqualTo(2));
    }

    [Test]
    public async Task CheckTakesNoRoomAndCountsWhoIsTurnedAway()
    {
        await Set(High with { DailyCap = 1 });
        for (var i = 0; i < 5; i++)
        {
            Assert.That(await Guard.CheckAsync("20.0.0.1", Eu), Is.EqualTo(GuardAnswer.Pass));
        }
        await Request("20.0.0.1");
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu), Is.EqualTo(GuardAnswer.Busy));
        Assert.That((await Guard.UseOfLimitsAsync())[0], Is.EqualTo(new LimitUse("daily_cap", 1, null, 1)));
    }

    [TestCase("", Eu, "sam.example")]
    [TestCase("not an ip", Eu, "sam.example")]
    [TestCase("20.0.0.1", "", "sam.example")]
    [TestCase("20.0.0.1", "a b\nSIGNUP_GUARD_ALERT", "sam.example")]
    [TestCase("20.0.0.1", Eu, " ")]
    public void ARequestThatCannotBeCountedIsRefused(string ip, string server, string domain) =>
        Assert.ThrowsAsync<InvalidGuardInputException>(() => Request(ip, domain, server));
}

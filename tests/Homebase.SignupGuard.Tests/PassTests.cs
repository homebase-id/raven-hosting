namespace Homebase.SignupGuard.Tests;

public class PassTests : GuardTestBase
{
    [SetUp]
    public Task TurnOn() => Set(High);

    [Test]
    public async Task APassWorksOnceForItsOwnName()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(await Guard.UseAsync(pass, "pippin.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(pass, " Sam.example ", Eu), Is.True);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("made-up")]
    public async Task NoPassNoIdentity(string? pass)
    {
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
    }

    [Test]
    public async Task ValidatingUsesNothingAndHoldsForItsOwnNameUntilUsedOrExpired()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(await Guard.ValidateAsync(pass, "pippin.example", Eu), Is.False);
        Assert.That(await Guard.ValidateAsync(pass, " Sam.example ", Eu), Is.True);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.True);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.False);
        Time.Now += SignupGuardService.PassLifetime;
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.False);
    }

    [Test]
    public async Task APassUsedTwiceAtOnceWorksOnce()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        var used = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Guard.UseAsync(pass, "sam.example", Eu))));
        Assert.That(used.Count(u => u), Is.EqualTo(1));
    }

    [Test]
    public async Task APassGivenBackWorksAgain()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        await Guard.UseAsync(pass, "sam.example", Eu);
        await Guard.UndoUseAsync(pass, "sam.example", Eu);
        await Guard.UndoUseAsync(null, "sam.example", Eu);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.True);
    }

    [Test]
    public async Task APassGivenBackAfterItRanOutIsGoodForAnotherTry()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Time.Now += SignupGuardService.PassLifetime - TimeSpan.FromMinutes(1);
        await Guard.UseAsync(pass, "sam.example", Eu);
        Time.Now += TimeSpan.FromMinutes(2);
        await Guard.UndoUseAsync(pass, "sam.example", Eu);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.True);
        Time.Now += SignupGuardService.RetryTime;
        await Guard.UndoUseAsync(pass, "sam.example", Eu);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.False, "one never used is not made longer");
    }

    [Test]
    public async Task APassIsGoodOnlyOnTheHostItWasGivenFor()
    {
        await Set(High with { DailyCap = 1 }, uncounted: [Na]);
        await Request("30.0.0.1", "pippin.example");
        var pass = (await Request("20.0.0.1", server: Na)).PassId!;
        Assert.That((await Request("20.0.0.1", passId: pass)).Answer, Is.EqualTo(GuardAnswer.Busy));
        Assert.That(await Guard.CheckAsync("20.0.0.1", Eu, pass), Is.EqualTo(GuardAnswer.Busy));
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Na), Is.True);
    }

    [Test]
    public async Task PassesGivenOverALimitEndWhenTheGuardIsTurnedOn()
    {
        await Set(High with { IpPerDay = 1 }, GuardMode.WatchOnly);
        var within = (await Request("20.0.0.1")).PassId!;
        var over = (await Request("20.0.0.1", "pippin.example")).PassId!;
        await Set(High with { IpPerDay = 1 });
        Assert.That(await Guard.ValidateAsync(over, "pippin.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(over, "pippin.example", Eu), Is.False);
        Assert.That(await Guard.UseAsync(within, "sam.example", Eu), Is.True);
    }

    [Test]
    public async Task APassWhoseAnswerWasLostIsGivenAgain()
    {
        await Set(High with { IpPerDay = 1 });
        var first = await Request("20.0.0.1");
        Assert.That(await Request("20.0.0.1"), Is.EqualTo(first));
        Assert.That((await Request("20.0.0.1", "pippin.example")).Answer, Is.EqualTo(GuardAnswer.TryLater));
        Assert.That((await Request("30.0.0.1")).PassId, Is.Not.EqualTo(first.PassId), "not to another address");
    }

    [TestCase(false, 1)]
    [TestCase(true, 24 * 7)]
    public async Task APassRunsOut(bool ownDomain, int hours)
    {
        var pass = (await Request("20.0.0.1", ownDomain: ownDomain)).PassId!;
        Time.Now += TimeSpan.FromHours(hours) - TimeSpan.FromMinutes(1);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.True);
        var again = await Request("20.0.0.1", passId: pass, ownDomain: ownDomain);
        Assert.That(again.PassId, Is.EqualTo(pass));
        Assert.That(again.ExpiresAt, Is.EqualTo((Time.Now + SignupGuardService.RetryTime).ToUnixTimeMilliseconds()));
        Time.Now += SignupGuardService.RetryTime - TimeSpan.FromMinutes(1);
        Assert.That(await Guard.ValidateAsync(pass, "sam.example", Eu), Is.True);
        Time.Now += TimeSpan.FromMinutes(1);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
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
        await Guard.UseAsync(pass, "sam.example", Eu);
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
    public async Task AUseTheHostNoLongerWaitsForUsesNothing()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        Assert.That(async () => await Guard.UseAsync(pass, "sam.example", Eu, new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.True);
    }

    [Test]
    public async Task OnlyTheHostAPassWasGivenForGivesItBack()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        await Guard.UseAsync(pass, "sam.example", Eu);
        await Guard.UndoUseAsync(pass, "sam.example", Na);
        await Guard.UndoUseAsync(pass, "pippin.example", Eu);
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
    }

    [Test]
    public async Task AskingAgainAndAgainDoesNotKeepAPassForever()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        var end = Time.Now + SignupGuardService.PassLifetime + SignupGuardService.RetryTime;
        while (Time.Now < end - TimeSpan.FromMinutes(1))
        {
            Time.Now += TimeSpan.FromMinutes(1);
            Assert.That((await Request("20.0.0.1", passId: pass)).PassId, Is.EqualTo(pass));
        }
        Time.Now = end;
        Assert.That((await Request("20.0.0.1", passId: pass)).PassId, Is.Not.EqualTo(pass));
    }

    [Test]
    public async Task GivingItBackAgainAndAgainDoesNotKeepAPassForever()
    {
        var pass = (await Request("20.0.0.1")).PassId!;
        var end = Time.Now + SignupGuardService.PassLifetime + SignupGuardService.RetryTime;
        while (Time.Now < end - TimeSpan.FromMinutes(1))
        {
            Time.Now += TimeSpan.FromMinutes(1);
            Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.True);
            await Guard.UndoUseAsync(pass, "sam.example", Eu);
        }
        Time.Now = end;
        Assert.That(await Guard.UseAsync(pass, "sam.example", Eu), Is.False);
    }

    [Test]
    public async Task ATestServerNeedsNoPass()
    {
        await Set(High, uncounted: [Na]);
        Assert.That(await Guard.ValidateAsync(null, "sam.example", Na), Is.True);
        Assert.That(await Guard.UseAsync(null, "sam.example", Na), Is.True);
        Assert.That(await Guard.UseAsync(null, "sam.example", Eu), Is.False);
    }

    [Test]
    public async Task AFloodBeforeTheGuardIsTurnedOnDoesNotUseUpTheCap()
    {
        var limits = High with { DailyCap = 20, IpPerDay = 5 };
        await Set(limits, GuardMode.WatchOnly);
        await Given(100, _ => "20.0.0.1");
        await Set(limits);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
        Assert.That((await Request("20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.TryLater));
    }

    [Test]
    public async Task AFloodBeforeAnyLimitWasSetDoesNotUseUpTheCapEither()
    {
        await Set(new GuardLimits(), GuardMode.WatchOnly);
        var passes = new List<string>();
        for (var i = 0; i < 100; i++)
        {
            passes.Add((await Request("20.0.0.1", $"flood{i}.example")).PassId!);
        }
        await Set(High with { DailyCap = 20, IpPerDay = 5 });
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
        var good = 0;
        for (var i = 0; i < 100; i++)
        {
            good += await Guard.UseAsync(passes[i], $"flood{i}.example", Eu) ? 1 : 0;
        }
        Assert.That(good, Is.EqualTo(5));
    }

    [Test]
    public async Task AServerThatBecomesATestOneFreesWhatItUsed()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits);
        await Given(5, Scattered, Na);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
        await Set(limits, uncounted: [Na]);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task AServerThatIsNoLongerATestOneIsHeldToTheLimitsForWhatItHas()
    {
        var limits = High with { IpPerDay = 2 };
        await Set(limits, uncounted: [Na]);
        var passes = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            passes.Add((await Request("20.0.0.1", $"flood{i}.example", Na)).PassId!);
        }
        await Set(limits);
        var good = 0;
        for (var i = 0; i < 10; i++)
        {
            good += await Guard.UseAsync(passes[i], $"flood{i}.example", Na) ? 1 : 0;
        }
        Assert.That(good, Is.EqualTo(2));
    }

    [TestCase("20.0.0.1", "20.0.0.0/24")]
    [TestCase("2a00:1:2:3::9", "2a00:1:2:3::/80")]
    public async Task AnAddressTrustedLaterKeepsThePassesItHas(string ip, string trusted)
    {
        var limits = High with { IpPerDay = 1 };
        await Set(limits, GuardMode.WatchOnly);
        await Request(ip);
        var second = (await Request(ip, "pippin.example")).PassId!;
        await Set(limits, trusted: [trusted]);
        Assert.That(await Guard.UseAsync(second, "pippin.example", Eu), Is.True);
        Assert.That((await Request(ip, "merry.example")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task IdentitiesAlreadyMadeStayCountedWhenTheirAddressIsNoLongerTrusted()
    {
        var limits = High with { DailyCap = 10, IpPerDay = 2 };
        await Set(limits, trusted: ["20.0.0.1"]);
        for (var i = 0; i < 10; i++)
        {
            var pass = (await Request("20.0.0.1", $"event{i}.example")).PassId;
            Assert.That(await Guard.UseAsync(pass, $"event{i}.example", Eu), Is.True);
        }
        await Set(limits);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
        await Set(limits, GuardMode.WatchOnly);
        await Set(limits);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
    }

    [Test]
    public async Task IdentitiesMadeOnATestServerNeverCountLater()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits, uncounted: [Na]);
        for (var i = 0; i < 10; i++)
        {
            await Guard.UseAsync((await Request(Scattered(i), $"test{i}.example", Na)).PassId, $"test{i}.example", Na);
        }
        await Set(limits);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task AServerListedByMistakeCountsAgainWhenItIsRemoved()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits);
        for (var i = 0; i < 5; i++)
        {
            await Guard.UseAsync((await Request(Scattered(i), $"real{i}.example")).PassId, $"real{i}.example", Eu);
        }
        await Set(limits, uncounted: [Eu]);
        await Set(limits);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
    }

    [Test]
    public async Task APassFromATestServerThatCountedWhenUsedStaysCounted()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits, uncounted: [Na]);
        var passes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            passes.Add((await Request(Scattered(i), $"real{i}.example", Na)).PassId!);
        }
        await Set(limits);
        for (var i = 0; i < 5; i++)
        {
            await Guard.UseAsync(passes[i], $"real{i}.example", Na);
        }
        await Set(limits, trusted: ["40.0.0.1"]);
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
    }

    [Test]
    public async Task APassGivenInWatchOnlyButUsedWhileOnStaysCounted()
    {
        var limits = High with { DailyCap = 5, IpPerDay = 5 };
        await Set(limits, GuardMode.WatchOnly);
        var passes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            passes.Add((await Request("20.0.0.1", $"real{i}.example")).PassId!);
        }
        await Set(limits);
        for (var i = 0; i < 5; i++)
        {
            await Guard.UseAsync(passes[i], $"real{i}.example", Eu);
        }
        await Set(limits with { IpPerDay = 2 }, GuardMode.WatchOnly);
        await Set(limits with { IpPerDay = 2 });
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Busy));
    }

    [Test]
    public async Task AFinishedFloodBeforeAnyLimitWasSetDoesNotUseUpTheCap()
    {
        await Set(new GuardLimits(), GuardMode.WatchOnly);
        for (var i = 0; i < 30; i++)
        {
            await Guard.UseAsync((await Request("20.0.0.1", $"flood{i}.example")).PassId, $"flood{i}.example", Eu);
        }
        await Set(High with { DailyCap = 20, IpPerDay = 5 });
        Assert.That((await Request("30.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
    }

    [Test]
    public async Task ItCanBeTurnedOnWithAHugeLimit()
    {
        var limits = High with { HourlyCap = int.MaxValue };
        await Set(limits, GuardMode.WatchOnly);
        await Request("20.0.0.1");
        Time.Now += TimeSpan.FromHours(2);
        await Request("20.0.0.2", "pippin.example");
        await Set(limits);
        Assert.That((await Guard.GetSettingsAsync()).Mode, Is.EqualTo(GuardMode.On));
    }

    [Test]
    public async Task PassesJudgedAgainGetOnlyTheRoomThatLaterOnesLeft()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits, uncounted: [Na]);
        var test = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            test.Add((await Request(Scattered(i), $"test{i}.example", Na, ownDomain: true)).PassId!);
        }
        Time.Now += TimeSpan.FromHours(6);
        await Given(3, i => Scattered(i + 100));
        await Set(limits);
        var good = 0;
        for (var i = 0; i < 5; i++)
        {
            good += await Guard.ValidateAsync(test[i], $"test{i}.example", Na) ? 1 : 0;
        }
        Assert.That(good, Is.EqualTo(2));
    }

    [Test]
    public async Task TurningItOnKeepsWhatWasWithinTheLimitsEachDay()
    {
        var limits = High with { DailyCap = 5 };
        await Set(limits, GuardMode.WatchOnly);
        var passes = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            passes.Add((await Request(Scattered(i), $"own{i}.example", ownDomain: true)).PassId!);
            Time.Now += TimeSpan.FromHours(6);
        }
        await Set(limits);
        for (var i = 0; i < 12; i++)
        {
            Assert.That(await Guard.ValidateAsync(passes[i], $"own{i}.example", Eu), Is.True);
        }
    }

    [Test]
    public async Task ChangingAListLeavesEveryoneElsesPassesAlone()
    {
        await Set(High);
        await Request("20.0.0.1");
        var second = (await Request("20.0.0.1", "pippin.example")).PassId!;
        await Set(High with { IpPerDay = 1 });
        await Set(High with { IpPerDay = 1 }, trusted: ["30.0.0.1"], uncounted: [Na]);
        Assert.That(await Guard.UseAsync(second, "pippin.example", Eu), Is.True);
    }

    [Test]
    public async Task ManySignupsAtOnceDoNotTakeEveryThread()
    {
        using var locked = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path}");
        locked.Open();
        var holding = locked.BeginTransaction();
        var asked = Enumerable.Range(0, 200).Select(i => Task.Run(() => Request(Scattered(i), $"many{i}.example"))).ToArray();
        await Task.Delay(500);
        var other = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => { });
        Assert.That(other.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
        await holding.RollbackAsync();
        Assert.That((await Task.WhenAll(asked)).Count(r => r.Answer == GuardAnswer.Pass), Is.EqualTo(200));
    }

    [Test]
    public async Task AFloodFromVeryManyAddressesIsNotAllKept()
    {
        await Set(High, GuardMode.WatchOnly);
        Fill("""
            INSERT INTO signup_guard_passes (id, domain, server, given_at, expires_at, longest_until, ip, subnet, trusted, counted)
            SELECT 'p' || n, 'flood.example', 'eu', @now, @now, @now, 'ip' || n, 'subnet', 0, 1 FROM numbers
            """);
        Assert.That((await Request("20.0.0.1")).Answer, Is.EqualTo(GuardAnswer.Pass));
        Assert.That(PassesKept(), Is.EqualTo(SignupGuardService.MostKept));
    }

    [Test]
    public async Task RefusalsOfVeryManyAddressesAreCountedTogether()
    {
        await Set(High with { IpPerDay = 1 });
        await Request("20.0.0.1");
        Fill("""
            INSERT INTO signup_guard_refusals (hour, over_limit, ip, server, times)
            SELECT @now, 'ip_per_day', 'ip' || n, 'eu', 1 FROM numbers
            """);
        for (var i = 0; i < 3; i++)
        {
            Assert.That((await Request("20.0.0.1", $"other{i}.example")).Answer, Is.EqualTo(GuardAnswer.TryLater));
        }
        Assert.That(Number("SELECT times FROM signup_guard_refusals WHERE ip = 'other';"), Is.EqualTo(3));
    }

    // As many rows as are kept, in one go
    private void Fill(string insert) => Number(
        $"WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < {SignupGuardService.MostKept}) {insert}; SELECT 1;");

    [Test]
    public async Task AFloodThroughATestServerIsNotAllKept()
    {
        await Set(High, uncounted: [Na]);
        Assert.That(await Given(SignupGuardService.MostKeptPerIp + 5, _ => "20.0.0.1", Na), Is.EqualTo(SignupGuardService.MostKeptPerIp + 5));
        Assert.That(PassesKept(), Is.EqualTo(SignupGuardService.MostKeptPerIp));
    }

    private long PassesKept() => Number("SELECT COUNT(*) FROM signup_guard_passes;");

    private long Number(string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@now", Time.Now.ToUnixTimeMilliseconds());
        return (long)command.ExecuteScalar()!;
    }

    [Test]
    public async Task AFloodInWatchOnlyIsNotAllKept()
    {
        await Set(High, GuardMode.WatchOnly);
        Assert.That(await Given(SignupGuardService.MostKeptPerIp + 5, _ => "20.0.0.1"), Is.EqualTo(SignupGuardService.MostKeptPerIp + 5));
        Assert.That((await Guard.UseOfLimitsAsync()).Single(u => u.Name == "daily_cap").Used, Is.EqualTo(SignupGuardService.MostKeptPerIp));
    }

    [Test]
    public async Task InWatchOnlyNoPassIsNeeded()
    {
        await Set(High, GuardMode.WatchOnly);
        Assert.That(await Guard.ValidateAsync(null, "sam.example", Eu), Is.True);
        Assert.That(await Guard.UseAsync(null, "sam.example", Eu), Is.True);
    }
}

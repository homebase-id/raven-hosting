using Homebase.SignupGuard.Chat;

namespace Homebase.SignupGuard.Tests;

public class NewsTests : GuardTestBase
{
    private async Task<IReadOnlyList<string>> TakeAsync()
    {
        Time.Now += SignupGuardService.NewsDelay;
        var taken = new List<string>();
        while (await Guard.NextNewsAsync() is { } news)
        {
            taken.Add(news.Alert.ToString());
            await Guard.NewsDoneAsync(news.Id);
        }
        return taken;
    }

    [Test]
    public async Task WhatIsKnownOfOneSignupIsToldTogetherAndOnce()
    {
        await Set(High, uncounted: ["test.example"]);
        await Guard.UseAsync(null, "sam.example", "test.example");
        await Guard.NoteSignupAsync("sam.example", "CODE", [("code", "CODE"), ("plan", "Free")]);
        Assert.That(await Guard.NextNewsAsync(), Is.Null);
        Assert.That(await TakeAsync(), Is.EqualTo(new[] { "event=new_identity identity=sam.example server=test.example test=yes code=CODE plan=Free" }));
        Assert.That(await TakeAsync(), Is.Empty);
        Assert.That(Logged.Copy(), Has.None.Contain("sam.example"), "it is not in the log");
    }

    [Test]
    public async Task ASignupThatFailedIsNotTold()
    {
        await Set(High, GuardMode.WatchOnly);
        await Guard.UseAsync(null, "sam.example", Eu);
        await Guard.UndoUseAsync(null, "sam.example", Eu);
        await Guard.NoteSignupAsync("pippin.example", "CODE", []);
        await Guard.NoteSignupAsync("merry.example", "CODE", []);
        await Guard.ForgetSignupAsync("CODE", "merry.example");
        await Set(High);
        await Guard.UseAsync(null, "refused.example", Eu);
        Assert.That(await TakeAsync(), Is.EqualTo(new[] { "event=new_identity identity=pippin.example" }));
    }

    [Test]
    public async Task OnlyTheSignupThatFailedIsLeftOut()
    {
        await Set(High, GuardMode.WatchOnly);
        await Guard.NoteSignupAsync("pippin.example", "CODE", []);
        // Both of its undo calls, of the pass and of the code
        await Guard.UseAsync(null, "merry.example", Eu);
        await Guard.NoteSignupAsync("merry.example", "CODE", []);
        await Guard.UndoUseAsync(null, "merry.example", Eu);
        await Guard.ForgetSignupAsync("CODE", "merry.example");
        Assert.That(await TakeAsync(), Is.EqualTo(new[] { "event=new_identity identity=pippin.example" }));
    }

    [Test]
    public async Task AnOlderRecordOfTheNameDoesNotTellAFailedSignup()
    {
        await Set(High);
        async Task<string> PassAsync(string ip) => (await Request(ip)).PassId!;
        var first = await PassAsync("20.0.0.1");
        await Guard.UseAsync(first, "sam.example", Eu);
        Assert.That(await TakeAsync(), Has.Count.EqualTo(1));
        var second = await PassAsync("30.0.0.1");
        await Guard.UseAsync(second, "sam.example", Eu);
        await Guard.UndoUseAsync(second, "sam.example", Eu);
        Assert.That(await TakeAsync(), Is.Empty);

        // But another try that fails takes away nothing of the one that went well
        await Guard.UseAsync(await PassAsync("40.0.0.1"), "sam.example", Eu);
        await Guard.UndoUseAsync(second, "sam.example", Eu);
        Assert.That(await TakeAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ARetryThatFailsIsNotToldThoughTheFirstUndoNeverCame()
    {
        await Set(High);
        var first = (await Request("20.0.0.1")).PassId;
        await Guard.UseAsync(first, "sam.example", Eu);
        Time.Now += TimeSpan.FromMinutes(3);
        var second = (await Request("30.0.0.1")).PassId;
        await Guard.UseAsync(second, "sam.example", Eu);
        await Guard.NoteSignupAsync("sam.example", "CODE", []);
        Time.Now += TimeSpan.FromMinutes(3);
        Assert.That(await Guard.NextNewsAsync(), Is.Null, "the retry has its own five minutes");
        await Guard.UndoUseAsync(second, "sam.example", Eu);
        Assert.That(await TakeAsync(), Is.Empty);
    }

    [Test]
    public async Task ASecondSignupIsAsOldAsItself()
    {
        await Guard.NoteSignupAsync("sam.example", "CODE", []);
        Time.Now += TimeSpan.FromHours(6);
        await Guard.NoteSignupAsync("sam.example", "CODE", []);
        Assert.That(await Guard.DropNewsAsync(Time.Now - TimeSpan.FromHours(1)), Is.Zero);
        Assert.That(await TakeAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task NewsWaitsThroughARestart()
    {
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "sam.example", [("plan", "Veterans")]);
        Assert.That((await NewGuard().NextNewsAsync())!.Alert.ToString(), Is.EqualTo("event=purchase identity=sam.example plan=Veterans"));
    }

    [Test]
    public void ACardVerifiedIsToldByWhoAndWhetherItWasATest()
    {
        static string Text(string test, params string[] hidden) => ChatAlertText.For(ChatChoices.Shown(new GuardAlert(GuardAlert.CardVerified,
            [("identity", "sam.example"), ("test", test), ("link", "https://x/sam.example")]), hidden.ToHashSet())!);
        Assert.That(Text("no"), Is.EqualTo("✅ **Card verified: sam.example**\nThey can now have a public page.\nhttps://x/sam.example"));
        Assert.That(Text("yes", "card_verified.identity"), Is.EqualTo("✅ **Card verified**\nWith a test card"));
    }

    [Test]
    public void OnlyWhatIsChosenIsShown()
    {
        var purchase = new GuardAlert(GuardAlert.Purchase, [("identity", "sam.example"), ("plan", "Veterans"), ("price", "$5"), ("link", "https://x/sam.example")]);
        Assert.That(ChatChoices.Shown(purchase, new HashSet<string>()), Is.EqualTo(purchase).Using<GuardAlert, GuardAlert>((a, b) => a.ToString() == b.ToString()));
        Assert.That(ChatAlertText.For(ChatChoices.Shown(purchase, new HashSet<string> { "purchase.identity" })!), Is.EqualTo("💳 **Plan bought: Veterans**\nPrice: $5"));
        Assert.That(ChatChoices.Shown(purchase, new HashSet<string> { "purchase" }), Is.Null);
        var guardOff = new HashSet<string> { "guard" };
        Assert.That(ChatChoices.Shown(new GuardAlert("daily_cap_full", []), guardOff), Is.Null);
        Assert.That(ChatChoices.Shown(new GuardAlert(ChatAlerts.EndingEvent, []), guardOff), Is.Not.Null, "or they would just stop");
    }
}

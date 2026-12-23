using Homebase.SignupGuard.Chat;

namespace Homebase.SignupGuard.Tests;

public class NewsTests : GuardTestBase
{
    private async Task<IReadOnlyList<string>> TakeAsync()
    {
        Time.Now += SignupGuardService.NewsDelay;
        return [.. (await Guard.TakeNewsAsync()).Select(n => n.ToString())];
    }

    [Test]
    public async Task WhatIsKnownOfOneSignupIsToldTogetherAndOnce()
    {
        await Set(High, uncounted: ["test.example"]);
        await Guard.UseAsync(null, "sam.example", "test.example");
        await Guard.NoteSignupAsync("sam.example", "CODE", [("code", "CODE"), ("plan", "Free")]);
        Assert.That(await Guard.TakeNewsAsync(), Is.Empty);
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
        await Guard.ForgetSignupAsync("CODE");
        await Set(High);
        await Guard.UseAsync(null, "refused.example", Eu);
        Assert.That(await TakeAsync(), Is.EqualTo(new[] { "event=new_identity identity=pippin.example" }));
    }

    [Test]
    public async Task NewsWaitsThroughARestart()
    {
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "sam.example", [("plan", "Veterans")]);
        Assert.That((await NewGuard().TakeNewsAsync()).Single().ToString(), Is.EqualTo("event=purchase identity=sam.example plan=Veterans"));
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

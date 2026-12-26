using System.Net;
using System.Security.Cryptography;
using Homebase.SignupGuard.Chat;
using Microsoft.Extensions.Logging;

namespace Homebase.SignupGuard.Tests;

public class ChatAlertTests : GuardTestBase
{
    private const string Me = "alerts.example";
    private const string Frodo = "frodo.example";
    private const string Sam = "sam.example";

    private static readonly GuardAlert Full = new("daily_cap_full",
        [("count", "200"), ("cap", "200"), ("region", "createme.eu.example:150,createme.na.example:50"), ("top_network", "AS64500:90")]);

    private sealed class Secrets : IChatSecrets
    {
        public bool Lost { get; set; }
        public string Protect(string plain) => $"sealed {plain}";
        public string Unprotect(string cipher) => Lost ? throw new CryptographicException("no key") : cipher["sealed ".Length..];
    }

    private sealed class ChatLog(LogLines lines) : ILogger<ChatAlerts>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Log(logLevel, eventId, state, exception, formatter);
    }

    private FakeChatIdentity _identity = null!;
    private HttpClient _http = null!;
    private Secrets _secrets = null!;
    private ChatAlerts _chat = null!;

    [SetUp]
    public void SetUpChat()
    {
        _identity = new FakeChatIdentity();
        _http = new HttpClient(_identity);
        _secrets = new Secrets();
        _chat = new ChatAlerts(Path, _http, _secrets, Time, new ChatLog(Logged)) { BetweenTries = TimeSpan.Zero };
    }

    [TearDown]
    public void TearDownChat()
    {
        _http.Dispose();
        _identity.Dispose();
    }

    private Task ConnectAsync(string identity = Me) =>
        _chat.ConnectAsync(new ChatCredentials(identity, _identity.Token, _identity.SharedSecret), Frodo);

    private async Task<Guid> PostingAsync(string? title = "Ops")
    {
        var group = _identity.AddGroup(title, Me, Frodo, Sam);
        await ConnectAsync();
        await _chat.ChooseGroupAsync(group, default);
        await _chat.SetEnabledAsync(true);
        return group;
    }

    private Task SendAsync() => _chat.SendAsync(Full, default);

    private async Task<string?> LastErrorAsync() => (await _chat.StatusAsync())!.LastError;

    private int Failures => Logged.Copy().Count(l => l == "SIGNUP_GUARD_ALERT event=chat_failed");

    [Test]
    public async Task OnlyGroupsTheIdentityIsInAreListed()
    {
        var ops = _identity.AddGroup("ops", Me, Frodo);
        var nameless = _identity.AddGroup(null, Me.ToUpperInvariant(), Frodo, Sam);
        var old = _identity.Add("An old group", [Me, Frodo, Sam], [], []);
        _identity.Add("One to one", [Me, Frodo], [], []);
        _identity.AddLeftGroup("Left", Me, Frodo, Sam);
        _identity.AddGroup("Removed from", Frodo, Sam);
        _identity.Damage(_identity.AddGroup("Damaged", Me, Frodo));
        _identity.PageSize = 2;
        await ConnectAsync();

        var groups = await _chat.GroupsAsync(default);
        Assert.That(groups.Select(g => (g.Id, g.Name)), Is.EqualTo(new[] { (old, "An old group"), (nameless, $"{Frodo}, {Sam}"), (ops, "ops") }));
        Assert.That(groups[1].Members, Is.EqualTo(new[] { Me, Frodo, Sam }));
    }

    [Test]
    public async Task AnAlertIsAChatMessageToEveryoneElseInTheGroup()
    {
        var group = await PostingAsync();
        await SendAsync();

        var message = _identity.Messages.Single();
        Assert.That(message.Group, Is.EqualTo(group));
        Assert.That(message.Recipients, Is.EqualTo(new[] { Frodo, Sam }));
        Assert.That(message.Text, Is.EqualTo("**The daily sign-up cap is full**\n200 of 200. " +
                                             "By server: createme.eu.example 150, createme.na.example 50. Busiest provider: AS64500 90."));
        Assert.That((int)message.Metadata["fileMetadata"]!["appData"]!["fileType"]!, Is.EqualTo(7878));
        Assert.That((bool)message.Metadata["fileMetadata"]!["isEncrypted"]!, Is.True);
        Assert.That((bool)message.Metadata["fileMetadata"]!["allowDistribution"]!, Is.True);
        var push = message.Instructions["transitOptions"]!["appNotificationOptions"]!;
        Assert.That((string?)push["unEncryptedMessage"], Is.EqualTo("You have a new message in Ops"), "not what the alert says");
        Assert.That((Guid)push["tagId"]!, Is.EqualTo(message.Id));
        Assert.That((await _chat.StatusAsync())!.LastSentAt, Is.EqualTo(Time.Now.ToUnixTimeMilliseconds()));
    }

    [Test]
    public async Task NothingIsPostedUntilItIsTurnedOn()
    {
        await SendAsync();
        var group = _identity.AddGroup("Ops", Me, Frodo);
        await ConnectAsync();
        Assert.ThrowsAsync<ChatException>(() => _chat.SetEnabledAsync(true), "no group is chosen");
        await _chat.ChooseGroupAsync(group, default);
        await SendAsync();
        Assert.That(_identity.Messages, Is.Empty);

        await _chat.SendTestAsync(default);
        Assert.That(_identity.Messages, Has.Count.EqualTo(1), "a test is sent all the same");
        await _chat.SetEnabledAsync(true);
        await SendAsync();
        await _chat.SetEnabledAsync(false);
        await SendAsync();
        Assert.That(_identity.Messages, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AnAnswerThatIsLostPostsItAgainRatherThanTrustItWasSentOn()
    {
        await PostingAsync();
        _identity.LoseNextAnswer = true;
        await SendAsync();
        Assert.That(_identity.Messages, Has.Count.EqualTo(2));
        Assert.That(await LastErrorAsync(), Is.Null);
    }

    [Test]
    public async Task MembersWhoCannotGetItAreNamedOnThePageAndNotInTheLog()
    {
        await PostingAsync();
        _identity.Unreachable = [Sam];
        Assert.That(await _chat.SendTestAsync(default), Is.EqualTo(new[] { Sam }));
        await SendAsync();
        Assert.That(await LastErrorAsync(), Does.Contain(Sam));
        Assert.That((await _chat.StatusAsync())!.LastSentAt, Is.Not.Null);
        Assert.That(Logged.Copy(), Has.None.Contain(Sam));

        _identity.Unreachable = [Sam, Frodo];
        Assert.ThrowsAsync<ChatException>(() => _chat.SendTestAsync(default));
        await SendAsync();
        Assert.That(Failures, Is.EqualTo(1));
        Assert.That(await LastErrorAsync(), Does.Contain("cannot reach anyone"));
    }

    [Test]
    public async Task ItGivesUpAfterThreeTriesAndSaysSo()
    {
        await PostingAsync();
        _identity.Refuse = HttpStatusCode.ServiceUnavailable;
        var calls = _identity.Calls;
        await SendAsync();
        Assert.That(_identity.Calls - calls, Is.EqualTo(3));
        Assert.That(await LastErrorAsync(), Does.Contain("503"));
        Assert.That(Failures, Is.EqualTo(1));

        _identity.Refuse = null;
        await SendAsync();
        Assert.That(await LastErrorAsync(), Is.Null);
        Assert.That(_identity.Messages, Has.Count.EqualTo(1), "the lost alert is not posted later");
    }

    [Test]
    public async Task ARevokedConnectionIsNotTriedAgain()
    {
        await PostingAsync();
        _identity.Refuse = HttpStatusCode.Unauthorized;
        var calls = _identity.Calls;
        await SendAsync();
        Assert.That(_identity.Calls - calls, Is.EqualTo(1));
        Assert.That(await LastErrorAsync(), Does.Contain("Connect it again"));
    }

    [Test]
    public async Task AGroupItWasRemovedFromIsSaid()
    {
        _identity.Remove(await PostingAsync());
        await SendAsync();
        Assert.That(await LastErrorAsync(), Does.Contain("not in the chat group any more"));
    }

    [Test]
    public async Task APrivateChatDriveIsSaidAndNotTakenForDamage()
    {
        _identity.MakePrivate(await PostingAsync());
        await SendAsync();
        Assert.That(await LastErrorAsync(), Does.Contain("private drive"));
    }

    [Test]
    public async Task LostKeysAreSaidAndDoNotStopTheGuard()
    {
        await PostingAsync();
        _secrets.Lost = true;
        await SendAsync();
        Assert.That(Failures, Is.EqualTo(1));
        Assert.That(await LastErrorAsync(), Does.Contain("Connect it again"));
    }

    [Test]
    public async Task ConnectingTheSameIdentityAgainKeepsItsGroupAndAnotherStartsOver()
    {
        var group = await PostingAsync();
        Time.Now += TimeSpan.FromDays(100);
        await ConnectAsync();
        var status = (await _chat.StatusAsync())!;
        Assert.That((status.GroupId, status.Enabled), Is.EqualTo(((Guid?)group, true)));
        Assert.That(status.EndsAt, Is.EqualTo((Time.Now + ChatAlerts.ConnectionLifetime).ToUnixTimeMilliseconds()));

        await ConnectAsync("other.example");
        status = (await _chat.StatusAsync())!;
        Assert.That((status.Identity, status.GroupId, status.Enabled), Is.EqualTo(("other.example", (Guid?)null, false)));
        await _chat.DisconnectAsync();
        Assert.That(await _chat.StatusAsync(), Is.Null);
    }

    [Test]
    public async Task ItIsCheckedOnceADay()
    {
        await PostingAsync();
        var calls = _identity.Calls;
        await _chat.CheckAsync(default);
        await _chat.CheckAsync(default);
        Assert.That(_identity.Calls - calls, Is.EqualTo(1));
        Assert.That(_identity.Messages, Is.Empty);

        _identity.Refuse = HttpStatusCode.Forbidden;
        Time.Now += TimeSpan.FromDays(1);
        await _chat.CheckAsync(default);
        Assert.That(Failures, Is.EqualTo(1));
        Assert.That((await _chat.StatusAsync())!.CheckError, Is.Not.Null);
    }

    [Test]
    public async Task ACheckThatFailedForNowIsDoneAgainTheNextHourAndLoggedOnce()
    {
        await PostingAsync();
        _identity.Refuse = HttpStatusCode.ServiceUnavailable;
        await _chat.CheckAsync(default);
        await _chat.CheckAsync(default);
        Assert.That(Failures, Is.EqualTo(1));
        Assert.That((await _chat.StatusAsync())!.CheckError, Is.Not.Null);
        _identity.Refuse = null;
        await _chat.CheckAsync(default);
        Assert.That((await _chat.StatusAsync())!.CheckError, Is.Null);
    }

    [Test]
    public async Task AGoodCheckDoesNotHideAnAlertThatWasLost()
    {
        await PostingAsync();
        _identity.Refuse = HttpStatusCode.ServiceUnavailable;
        await SendAsync();
        _identity.Refuse = null;
        await _chat.CheckAsync(default);
        Assert.That(await LastErrorAsync(), Does.Contain("503"));
    }

    [Test]
    public async Task TheGuardsOwnAlertsArePosted()
    {
        await PostingAsync();
        var guard = NewGuard(_chat);
        await guard.AlertAsync("network_list_stale", [], TimeSpan.FromDays(1));
        Assert.That(() => _identity.Messages, Has.Count.EqualTo(1).After(5000, 20));
        Assert.That(_identity.Messages[0].Text, Does.Contain("list of internet providers"));
    }

    [Test]
    public void AnUnknownAlertSaysWhatTheLogDoesAndMarkdownInAValueIsShownAsItIs()
    {
        Assert.That(ChatAlertText.For(new GuardAlert("some_new", [("a", "1")])), Does.Contain("event=some\\_new a=1"));
        Assert.That(ChatAlertText.For(new GuardAlert("limit_changed", [("limit", "daily_cap"), ("old", "none"), ("new", "5"), ("by", "a*b")])),
            Does.Contain("Daily cap changed").And.Contain("not set → **5**").And.Contain("Changed by a\\*b"));
    }

    [Test]
    public async Task TheLongestTextStillFitsInAMessage()
    {
        await PostingAsync();
        await _chat.SendAsync(new GuardAlert("long", [("a", new string('\u4e2d', 5000))]), default);
        Assert.That(_identity.Messages.Single().Text, Has.Length.EqualTo(800).And.EndsWith("…"));
    }
}

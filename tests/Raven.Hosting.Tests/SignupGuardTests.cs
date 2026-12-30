using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Web;
using Homebase.SignupGuard;
using Homebase.SignupGuard.Chat;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Raven.Hosting.Tests;

/// <summary>
/// The sign-up guard over HTTP: the API the identity hosts call, and its admin page. What it counts and refuses is in
/// Homebase.SignupGuard.Tests.
/// </summary>
public class SignupGuardTests
{
    private const string Root = "/api/v1/signup-guard";
    private const string Page = "/admin/signup-guard";
    private const string SwitchOn = "role=\"switch\" aria-checked=\"true\"";
    private const string SwitchOff = "role=\"switch\" aria-checked=\"false\"";
    private const string Frodo = "frodo.dotyou.cloud";
    private const string Eu = "createme.eu.example";

    private static readonly (string, string)[] Limits =
    [
        ("daily_cap", "2"), ("hourly_cap", "100"), ("ip_per_day", "100"), ("ip_per_30_days", "100"),
        ("subnet_per_day", "100"), ("network_per_day", "100"),
    ];

    private InvitationCodeServer _server = null!;
    private HttpClient _host = null!;
    private HttpClient _browser = null!;

    [SetUp]
    public void SetUp()
    {
        // 100 requests a minute for each address, which the guard's calls are not held to
        _server = new InvitationCodeServer(requestsPerMinutePerIp: 100);
        _host = _server.ClientWithKey(InvitationCodeServer.SignupKey);
        _browser = _server.Browser();
    }

    [TearDown]
    public void TearDown()
    {
        _host.Dispose();
        _browser.Dispose();
        _server.Dispose();
    }

    private SignupGuardService Guard => _server.Services.GetRequiredService<SignupGuardService>();

    private Task TurnOnAsync(int dailyCap = 2) => Guard.ChangeSettingsAsync(s => s with
    {
        Mode = GuardMode.On,
        Limits = new GuardLimits(dailyCap, 1000, 1000, 1000, 1000, 1000),
    }, Frodo);

    private async Task<T> PostAsync<T>(string path, object body)
    {
        var response = await _host.PostAsJsonAsync(Root + path, body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private Task<GuardAnswerResponse> RequestAsync(string domain, string? passId = null) =>
        PostAsync<GuardAnswerResponse>("/request", new { domain, ip = "20.0.0.1", server = Eu, passId });

    [Test]
    public async Task ASignupTakesAPassUsesItAndMayGiveItBack()
    {
        await TurnOnAsync();
        Assert.That((await PostAsync<GuardAnswerResponse>("/check", new { ip = "20.0.0.1", server = Eu })).Answer, Is.EqualTo("pass"));
        var pass = await RequestAsync("sam.example");
        Assert.That(pass.Answer, Is.EqualTo("pass"));
        Assert.That(await RequestAsync("sam.example", pass.PassId), Is.EqualTo(pass));

        var use = new { passId = pass.PassId, domain = "sam.example", server = Eu };
        Assert.That((await PostAsync<GuardValidateResponse>("/validate", use)).Valid, Is.True);
        Assert.That((await PostAsync<GuardUseResponse>("/use", use)).Used, Is.True);
        Assert.That((await PostAsync<GuardValidateResponse>("/validate", use)).Valid, Is.False);
        Assert.That((await PostAsync<GuardUseResponse>("/use", use)).Used, Is.False);
        var undone = await _host.PostAsJsonAsync(Root + "/undo-use", use);
        Assert.That(undone.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await PostAsync<GuardUseResponse>("/use", use)).Used, Is.True);
    }

    [Test]
    public async Task OverTheCapItSaysBusyAndGivesNoPass()
    {
        await TurnOnAsync(dailyCap: 1);
        await RequestAsync("sam.example");
        Assert.That(await RequestAsync("pippin.example"), Is.EqualTo(new GuardAnswerResponse("busy")));
        Assert.That((await PostAsync<GuardAnswerResponse>("/check", new { ip = "30.0.0.1", server = Eu })).Answer, Is.EqualTo("busy"));
    }

    [TestCase("/check")]
    [TestCase("/request")]
    [TestCase("/validate")]
    [TestCase("/use")]
    [TestCase("/undo-use")]
    public async Task OnlyTheSignupKeyWorks(string path)
    {
        using var none = _server.ClientWithKey(null);
        using var create = _server.ClientWithKey(InvitationCodeServer.CreateKey);
        Assert.That((await none.PostAsJsonAsync(Root + path, new { })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await create.PostAsJsonAsync(Root + path, new { })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ARequestWithoutTheVisitorsAddressIsABadRequest()
    {
        var response = await _host.PostAsJsonAsync(Root + "/request", new { domain = "sam.example", server = Eu });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task EveryVisitorOfOneHostIsNotHeldToOneAddresssRequestLimit()
    {
        for (var i = 0; i < 120; i++)
        {
            await PostAsync<GuardAnswerResponse>("/check", new { ip = "20.0.0.1", server = Eu });
        }
    }

    [Test]
    public async Task WithoutTheKeyTheRequestLimitHolds()
    {
        using var stranger = _server.ClientWithKey("wrong");
        HttpStatusCode last = default;
        for (var i = 0; i < 110; i++)
        {
            last = (await stranger.PostAsJsonAsync(Root + "/check", new { })).StatusCode;
        }
        Assert.That(last, Is.EqualTo(HttpStatusCode.TooManyRequests));
    }

    [Test]
    public async Task OnlyAdminsSeeThePage()
    {
        Assert.That((await _browser.GetAsync(Page)).StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        await SignInAsync(admin: false);
        Assert.That((await _browser.GetAsync(Page)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task AnAdminSetsTheLimitsThenTurnsItOn()
    {
        await SignInAsync(admin: true);
        var page = await GetPageAsync();
        Assert.That(page, Does.Contain("Refusing sign-ups: <span class=\"text-amber-700\">off</span>").And.Contain("first set and save every limit").And.Contain(SwitchOff));

        var saved = await PostFormAsync(Page, page,
            [.. Limits, ("trusted_ips", "203.0.113.0/24\r\n20.0.0.9\r\n"), ("uncounted_servers", "Bleeding.example")]);
        Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), await saved.Content.ReadAsStringAsync());
        page = await GetPageAsync();
        Assert.That(page, Does.Contain(SwitchOff).And.Contain("203.0.113.0/24").And.Not.Contain("first set and save every limit"));

        await PostFormAsync($"{Page}/mode", page, ("mode", "on"));
        var settings = await Guard.GetSettingsAsync();
        Assert.That(settings.Mode, Is.EqualTo(GuardMode.On));
        Assert.That(settings.Limits.DailyCap, Is.EqualTo(2));
        Assert.That(settings.TrustedIps, Is.EqualTo(new[] { "203.0.113.0/24", "20.0.0.9" }));
        Assert.That(settings.UncountedServers, Is.EqualTo(new[] { "bleeding.example" }));
        Assert.That((await Guard.ChangesAsync())[0].ChangedBy, Is.EqualTo(Frodo));

        page = await GetPageAsync();
        Assert.That(page, Does.Contain(SwitchOn).And.Contain(Frodo));
    }

    [Test]
    public async Task AnAdminMakesTheInvitationCodeOptionalOnOneServer()
    {
        await SignInAsync(admin: true);
        Assert.That(await GetPageAsync(), Does.Contain($"Invitation code required on {InvitationCodeServer.Hosts[0]}").And.Not.Contain(Eu));
        await RequestAsync("sam.example");
        Assert.That((await PostAsync<GuardCodeResponse>("/invitation-code", new { server = Eu })).Required, Is.True);
        Assert.That(await PostAsync<GuardCheckResponse>("/check", new { ip = "20.0.0.1", server = Eu }), Is.EqualTo(new GuardCheckResponse("pass", true)));
        var page = await GetPageAsync();
        Assert.That(page, Does.Contain($"Invitation code required on {Eu}").And.Contain("Code required"), "listed once someone signs up there");

        await PostFormAsync($"{Page}/code", page, ("server", Eu), ("required", "false"));
        Assert.That((await PostAsync<GuardCodeResponse>("/invitation-code", new { server = Eu })).Required, Is.False);
        Assert.That(await PostAsync<GuardCheckResponse>("/check", new { ip = "20.0.0.1", server = Eu }), Is.EqualTo(new GuardCheckResponse("pass", false)));
        page = await GetPageAsync();
        Assert.That(page, Does.Contain("Code optional").And.Contain("nothing stops someone creating identities in bulk"));

        // Saving the limits leaves it as it is
        await PostFormAsync(Page, page, Limits);
        Assert.That(await Guard.IsCodeRequiredAsync(Eu), Is.False);
        await PostFormAsync($"{Page}/code", page, ("server", Eu), ("required", "true"));
        Assert.That((await PostAsync<GuardCodeResponse>("/invitation-code", new { server = Eu })).Required, Is.True);
    }

    [Test]
    public async Task WithoutACodeTheyStartOnTheFreePlanAsItIsThen()
    {
        using var admin = _server.ClientWithKey(InvitationCodeServer.CreateKey);
        async Task<List<PlanGrant>> PlansOfAsync(string identity) =>
            (await admin.GetFromJsonAsync<List<PlanGrant>>($"/api/v1/plans/grants/?identity={identity}"))!;
        (await admin.PatchAsJsonAsync("/api/v1/plans/free",
            new { quotaBytes = 5L << 30, publicWebPresence = false, publicEmail = true, emailAliases = 2 })).EnsureSuccessStatusCode();
        var use = new { domain = "sam.example", server = Eu, withoutCode = true };

        Assert.That(await PostAsync<GuardUseResponse>("/use", use),
            Is.EqualTo(new GuardUseResponse(true, new GuardStartPlan("free", 5L << 30, false, true, 2))));
        var plan = (await PlansOfAsync("sam.example")).Single();
        Assert.That((plan.PlanId, plan.QuotaBytes, plan.Source), Is.EqualTo(("free", (long?)5L << 30, PlanGrantSource.Signup)));

        Assert.That((await PostAsync<GuardUseResponse>("/use", new { domain = "pippin.example", server = Eu })).Plan, Is.Null, "their code says");
        Assert.That(await PlansOfAsync("pippin.example"), Is.Empty);

        // Another sign-up for the name failed, one with a code
        (await _host.PostAsJsonAsync(Root + "/undo-use", new { domain = "sam.example", server = Eu })).EnsureSuccessStatusCode();
        Assert.That(await PlansOfAsync("sam.example"), Has.Count.EqualTo(1));

        // Their sign-up failed
        (await _host.PostAsJsonAsync(Root + "/undo-use", use)).EnsureSuccessStatusCode();
        Assert.That(await PlansOfAsync("sam.example"), Is.Empty);
        Assert.That((await admin.DeleteAsync("/api/v1/plans/free")).StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "it is always there");
    }

    [Test]
    public async Task ARefusedFormComesBackAsItWasTyped()
    {
        await SignInAsync(admin: true);
        var refused = await PostFormAsync(Page, await GetPageAsync(), [.. Limits[1..], ("daily_cap", "77"), ("trusted_ips", "0.0.0.0/0")]);
        var html = await refused.Content.ReadAsStringAsync();
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(html, Does.Contain("too wide to trust").And.Contain("value=\"77\"").And.Contain("0.0.0.0/0</textarea>"));
        Assert.That((await Guard.GetSettingsAsync()).Limits, Is.EqualTo(new GuardLimits()));
    }

    [Test]
    public async Task AFormFromAnOlderPageKeepsWhatAnotherAdminChanged()
    {
        await SignInAsync(admin: true);
        await PostFormAsync(Page, await GetPageAsync(), Limits);
        var older = await GetPageAsync();
        await Guard.ChangeSettingsAsync(s => s with { Limits = s.Limits with { DailyCap = 1 } }, "sam.example");

        Assert.That(older, Does.Contain("name=\"was_daily_cap\" value=\"2\""));
        await PostFormAsync(Page, older,
            [.. Limits, .. Limits.Select(l => ("was_" + l.Item1, l.Item2)), ("trusted_ips", "203.0.113.0/24")]);
        var settings = await Guard.GetSettingsAsync();
        Assert.That(settings.Limits.DailyCap, Is.EqualTo(1));
        Assert.That(settings.TrustedIps, Is.EqualTo(new[] { "203.0.113.0/24" }));
    }

    [Test]
    public async Task ALongListOfAddressesCanBeSaved()
    {
        await SignInAsync(admin: true);
        var ranges = string.Join("\r\n", Enumerable.Range(0, 250).Select(i => $"203.0.{i}.0/24"));
        await PostFormAsync(Page, await GetPageAsync(), [.. Limits, ("trusted_ips", ranges)]);
        Assert.That((await Guard.GetSettingsAsync()).TrustedIps, Has.Count.EqualTo(250));
    }

    [Test]
    public async Task ALinkFromElsewhereCannotPutItsTextOnThePage()
    {
        await SignInAsync(admin: true);
        var back = await _browser.GetAsync($"/admin/chat/callback?error=x&error_description=go-to-evil.example");
        var page = await _browser.GetStringAsync(back.Headers.Location);
        Assert.That(page, Does.Contain("expired or was already used").And.Not.Contain("evil.example"));
    }

    [Test]
    public async Task AnAdminResetsALimitAndClearsAnAddress()
    {
        await TurnOnAsync(dailyCap: 1);
        await SignInAsync(admin: true);
        await RequestAsync("sam.example");
        Assert.That((await RequestAsync("pippin.example")).Answer, Is.EqualTo("busy"));

        await PostFormAsync($"{Page}/reset", await GetPageAsync(), ("limit", "daily_cap"));
        Assert.That((await RequestAsync("pippin.example")).Answer, Is.EqualTo("pass"));

        async Task<string> ClearAsync(string addresses) => await _browser.GetStringAsync(
            (await PostFormAsync($"{Page}/clear", await GetPageAsync(), ("addresses", addresses))).Headers.Location);
        Assert.That(await ClearAsync("20.0.0.0/24"), Does.Contain("2 sign-ups from there no longer count"));
        Assert.That(await ClearAsync("20.0.0.0/24"), Does.Contain("Nothing was counted from there"));
        Assert.That(await ClearAsync("20.0.0/24"), Does.Contain("is not an IP address or a range"));
    }

    [Test]
    public async Task ItCannotBeTurnedOnByHandWithoutLimits()
    {
        await SignInAsync(admin: true);
        var refused = await PostFormAsync($"{Page}/mode", await GetPageAsync(), ("mode", "on"));
        Assert.That(await _browser.GetStringAsync(refused.Headers.Location), Does.Contain("Not set: daily_cap, hourly_cap"));
        Assert.That((await Guard.GetSettingsAsync()).Mode, Is.EqualTo(GuardMode.WatchOnly));
        Assert.That((await _browser.PostAsync($"{Page}/mode", new FormUrlEncodedContent([new("mode", "on")]))).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "no antiforgery token");
    }

    [Test]
    public async Task AnAdminConnectsAnIdentityPicksItsGroupAndTurnsTheAlertsOn()
    {
        _server.ChatIdentity.Accept(_server.YouAuthIdentity.Token, _server.YouAuthIdentity.SharedSecret);
        var group = _server.ChatIdentity.AddGroup("Ops & <team>", Alerts, Frodo);
        await SignInAsync(admin: true);
        await ConnectChatAsync();
        var page = await GetPageAsync(ChatPage);
        Assert.That(page, Does.Contain("Ops &amp; &lt;team&gt;").And.Contain(Frodo).And.Not.Contain("Turn on</button>"));
        await PostFormAsync($"{ChatPage}/enabled", page, ("enabled", "true"));
        Assert.That((await Chat.StatusAsync())!.Enabled, Is.False, "there is no group yet");

        await PostFormAsync($"{ChatPage}/group", page, ("group", group.ToString()));
        await PostFormAsync($"{ChatPage}/test", page);
        Assert.That(_server.ChatIdentity.Messages.Single().Text, Does.Contain("Test message"));
        await PostFormAsync($"{ChatPage}/enabled", page, ("enabled", "true"));
        await TurnOnAsync();
        Assert.That(() => _server.ChatIdentity.Messages.Select(m => m.Text),
            Has.Some.Contain("Refusing sign-ups is on").After(5000, 50));
        Assert.That(await GetPageAsync(), Does.Contain($"by {Alerts}."));

        await PostFormAsync($"{ChatPage}/disconnect", page);
        Assert.That(await Chat.StatusAsync(), Is.Null);
        Assert.That(await GetPageAsync(ChatPage), Does.Contain("Connect an identity"));
    }

    [Test]
    public async Task EachAbuseReportIsToldInTheChatGroupWithoutWhatTheyWrote()
    {
        _server.ChatIdentity.Accept(_server.YouAuthIdentity.Token, _server.YouAuthIdentity.SharedSecret);
        var group = _server.ChatIdentity.AddGroup("Ops", Alerts, Frodo);
        await SignInAsync(admin: true);
        await ConnectChatAsync();
        await Chat.ChooseGroupAsync(group, default);
        await Chat.SetEnabledAsync(true);

        await FileReportAsync();
        await FileReportAsync();
        Assert.That(() => _server.ChatIdentity.Messages.Select(m => m.Text).ToList(), Has.Count.EqualTo(2).After(5000, 50));
        var messages = _server.ChatIdentity.Messages.Select(m => m.Text).ToList();
        Assert.That(messages, Has.Some.Contain("New abuse report: #1").And.Some.Contain("New abuse report: #2"));
        Assert.That(messages, Has.All.Contain($"https://{InvitationCodeServer.PublicDomain}/admin/reports").And.None.Contain("secret"));
    }

    [Test]
    public async Task ANewIdentityAndAPlanBoughtAreToldInTheChatGroup()
    {
        await PostingAsync();
        var code = await _server.CreateCodeAsync(maxUses: 5, owner: "sam.example", source: "launch");
        using var host = _server.ClientWithKey(InvitationCodeServer.SignupKey);
        await PostAsync<GuardUseResponse>("/use", new { domain = "pippin.example", server = Eu });
        (await host.PostAsJsonAsync($"{InvitationCodeServer.Root}/use", new { code = code.Code, identity = "pippin.example" })).EnsureSuccessStatusCode();
        // This one fails, and is given back
        (await host.PostAsJsonAsync($"{InvitationCodeServer.Root}/use", new { code = code.Code, identity = "merry.example" })).EnsureSuccessStatusCode();
        (await host.PostAsJsonAsync($"{InvitationCodeServer.Root}/undo-use", new { code = code.Code })).EnsureSuccessStatusCode();
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages, Is.Empty, "not before its sign-up can have failed");

        _server.Time.Offset += SignupGuardService.NewsDelay;
        await News.SendAsync(default);
        Assert.That(() => _server.ChatIdentity.Messages.Count, Is.EqualTo(1).After(5000, 50));
        var link = $"https://{InvitationCodeServer.PublicDomain}/admin/subscriptions";
        Assert.That(_server.ChatIdentity.Messages.Single().Text, Is.EqualTo(
            $"🆕 **New identity: pippin.example**\nPlan: Free, 60 GB\nInvitation code: {code.Code} (uses left: 4)\n" +
            $"Code from: sam.example (launch)\nServer: {Eu}\n{link}/pippin.example"));

        var plan = (await _server.Services.GetRequiredService<PlanStore>().GetAsync("veterans"))!;
        await _server.Services.GetRequiredService<SubscriptionService>().BuyAsync(Frodo, plan, plan.Prices.Single(p => p.Months == 12), null, "mollie");
        await News.SendAsync(default);
        Assert.That(() => _server.ChatIdentity.Messages.Select(m => m.Text), Has.Some.EqualTo(
            $"💳 **Plan bought: Veterans, 1 TB**\nBy: {Frodo}\nPrice: $50 / year\nPaid by: card\n{link}/{Frodo}").After(5000, 50));
    }

    [Test]
    public async Task AnAdminChoosesWhatIsPosted()
    {
        await PostingAsync();
        var page = await GetPageAsync(ChatPage);
        Assert.That(Regex.Matches(page, "name=\"show\"[^>]* checked"), Has.Count.EqualTo(ChatChoices.Names.Count()), "all of it at first");

        await PostFormAsync($"{ChatPage}/choices", page, ("show", "new_identity"), ("show", "new_identity.server"));
        page = await GetPageAsync(ChatPage);
        Assert.That(Regex.Matches(page, "name=\"show\"[^>]* checked"), Has.Count.EqualTo(2));
        await PostAsync<GuardUseResponse>("/use", new { domain = "pippin.example", server = Eu });
        await FileReportAsync();
        _server.Time.Offset += SignupGuardService.NewsDelay;
        await News.SendAsync(default);
        Assert.That(() => _server.ChatIdentity.Messages.Count, Is.EqualTo(1).After(5000, 50));
        await Task.Delay(300);
        Assert.That(_server.ChatIdentity.Messages.Single().Text, Is.EqualTo($"🆕 **New identity**\nServer: {Eu}"));
    }

    [Test]
    public async Task AFloodOfSignupsDoesNotFloodTheChatGroup()
    {
        await PostingAsync();
        for (var i = 0; i < ChatNews.MostSignupsPerHour + 5; i++)
        {
            await Guard.NoteSignupAsync($"name{i}.example", null, []);
        }
        _server.Time.Offset += SignupGuardService.NewsDelay;
        await News.SendAsync(default);
        Assert.That(() => _server.ChatIdentity.Messages.Count, Is.EqualTo(ChatNews.MostSignupsPerHour + 1).After(20000, 100));
        Assert.That(_server.ChatIdentity.Messages.Count(m => m.Text.Contains("More new identities")), Is.EqualTo(1));
    }

    [Test]
    public async Task NewsWaitsWhileTheChatIdentityIsAwayAndIsGivenUpOnInTheEnd()
    {
        await PostingAsync();
        _server.ChatIdentity.Refuse = HttpStatusCode.Forbidden;
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "pippin.example", []);
        await News.SendAsync(default);
        Assert.That(await Guard.NextNewsAsync(), Is.Not.Null);
        _server.ChatIdentity.Refuse = null;
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages, Is.Empty, "not at once");
        _server.Time.Offset += TimeSpan.FromMinutes(15);
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages, Has.Count.EqualTo(1));

        await Guard.NoteNewsAsync(GuardAlert.Purchase, "merry.example", []);
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "sam.example", []);
        _server.Time.Offset += TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1);
        await News.SendAsync(default);
        Assert.That(await Guard.NextNewsAsync(), Is.Null);
        Assert.That(_server.ChatIdentity.Messages, Has.Count.EqualTo(1), "old news is not posted any more");
    }

    [Test]
    public async Task NewsWhoseAnswerIsLostIsNotTriedForHours()
    {
        await PostingAsync();
        _server.ChatIdentity.LoseEveryAnswer = true;
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "pippin.example", []);
        await News.SendAsync(default);
        Assert.That(await Guard.NextNewsAsync(), Is.Null);
        Assert.That(_server.ChatIdentity.Messages, Has.Count.EqualTo(3), "as often as an alert, at most");
    }

    [Test]
    public async Task NewsRefusedByABusyServerWaits()
    {
        await PostingAsync();
        _server.ChatIdentity.RefuseMessages = HttpStatusCode.ServiceUnavailable;
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "pippin.example", []);
        await News.SendAsync(default);
        _server.ChatIdentity.RefuseMessages = null;
        _server.Time.Offset += TimeSpan.FromMinutes(15);
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task NewsThatWaitedIsCountedByWhenItHappened()
    {
        await PostingAsync();
        for (var i = 0; i < 40; i++)
        {
            await Guard.NoteNewsAsync(GuardAlert.Purchase, $"name{i}.example", []);
            _server.Time.Offset += TimeSpan.FromMinutes(6);
        }
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages, Has.Count.EqualTo(40), "ten an hour, for four hours");
    }

    [Test]
    public async Task WhatIsNotPostedTakesNoPlaceInTheHour()
    {
        await PostingAsync();
        await Chat.SetEnabledAsync(false);
        for (var i = 0; i < ChatNews.MostPurchasesPerHour + 5; i++)
        {
            await Guard.NoteNewsAsync(GuardAlert.Purchase, $"name{i}.example", []);
        }
        await News.SendAsync(default);
        await Chat.SetEnabledAsync(true);
        await Guard.NoteNewsAsync(GuardAlert.Purchase, "pippin.example", []);
        await News.SendAsync(default);
        Assert.That(_server.ChatIdentity.Messages.Single().Text, Does.Contain("pippin.example"));
    }

    [Test]
    public void ManyInAnHourAreSaidToBeManyOnceAnHour()
    {
        var time = new MovableTime();
        var allowance = new HourlyAllowance(30, time);
        var said = new List<Allowed>();
        // One every 90 seconds, 40 an hour, for 5 hours
        for (var i = 0; i < 200; i++)
        {
            said.Add(allowance.Next());
            time.Offset += TimeSpan.FromSeconds(90);
        }
        Assert.That(said.Count(a => a == Allowed.SayMore), Is.InRange(4, 5));
        Assert.That(said.Count(a => a == Allowed.Yes), Is.InRange(145, 160), "and thirty an hour are still told one by one");
    }

    private ChatNews News => _server.Services.GetRequiredService<ChatNews>();

    private async Task PostingAsync()
    {
        _server.ChatIdentity.Accept(_server.YouAuthIdentity.Token, _server.YouAuthIdentity.SharedSecret);
        var group = _server.ChatIdentity.AddGroup("Ops", Alerts, Frodo);
        await SignInAsync(admin: true);
        await ConnectChatAsync();
        await Chat.ChooseGroupAsync(group, default);
        await Chat.SetEnabledAsync(true);
    }

    [Test]
    public async Task AFloodOfReportsDoesNotFloodTheAlerts()
    {
        var told = new List<string>();
        var guard = new SignupGuardService(_server.GuardDatabasePath, _server.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SignupGuardService>.Instance, [new Recipient(told)]);
        var alerts = new ReportAlerts(guard, new UpgradeOptions(InvitationCodeServer.PublicDomain, null), _server.Time);
        for (var i = 1; i <= 50; i++)
        {
            alerts.Tell(i);
        }
        Assert.That(() => Told().Count, Is.EqualTo(ReportAlerts.MostPerHour + 1).After(5000, 50));
        await Task.Delay(200);
        Assert.That(Told().Count(e => e == "abuse_report"), Is.EqualTo(5));
        Assert.That(Told().Count(e => e == "abuse_reports_many"), Is.EqualTo(1));

        _server.Time.Offset += TimeSpan.FromHours(1);
        alerts.Tell(51);
        Assert.That(() => Told().Count(e => e == "abuse_report"), Is.EqualTo(6).After(5000, 50));

        List<string> Told()
        {
            lock (told)
            {
                return [.. told];
            }
        }
    }

    private sealed class Recipient(List<string> told) : IGuardAlertRecipient
    {
        public Task SendAsync(GuardAlert alert, CancellationToken cancellationToken)
        {
            lock (told)
            {
                told.Add(alert.Event);
            }
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task AnAdminDeletesAReport()
    {
        await FileReportAsync();
        await FileReportAsync();
        await SignInAsync(admin: true);
        var page = await GetPageAsync(ReportsPage);
        Assert.That(page, Does.Contain("#1: secret").And.Contain("#2: secret"));

        var done = await PostFormAsync($"{ReportsPage}/1/delete", page);
        page = await GetPageAsync(Location(done));
        Assert.That(page, Does.Contain("Report #1 is deleted").And.Not.Contain("#1: secret").And.Contain("#2: secret"));
        Assert.That(await GetPageAsync(Location(await PostFormAsync($"{ReportsPage}/1/delete", page))), Does.Contain("There is no report #1 any more"));
        Assert.That(Location(await PostFormAsync($"{ReportsPage}/1/delete", page, ("days", "7"))), Does.StartWith($"{ReportsPage}?days=7&"));
        await FileReportAsync();
        Assert.That(await GetPageAsync(ReportsPage), Does.Contain("#3: secret"), "a number is never used again");
        Assert.That((await _browser.PostAsync($"{ReportsPage}/2/delete", new FormUrlEncodedContent([]))).StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest), "no antiforgery token");
    }

    [Test]
    public async Task OnlyAdminsDeleteReports()
    {
        await FileReportAsync();
        await SignInAsync(admin: false);
        var refused = await PostFormAsync($"{ReportsPage}/1/delete", await GetPageAsync("/report"));
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await _server.Services.GetRequiredService<ReportStore>().ListAsync(), Has.Count.EqualTo(1));
    }

    private const string ReportsPage = "/admin/reports";

    private async Task FileReportAsync()
    {
        var filed = await PostFormAsync("/report", await GetPageAsync("/report"), ("ContactInfo", "secret@example.com"),
            ("ContentType", "a secret post"), ("Violation", "secret"), ("ContentAuthor", "secret.example"), ("Evidence", "secret link"));
        Assert.That(Location(filed), Is.EqualTo("/report?sent=true"));
    }

    [Test]
    public async Task ChatGroupsThatCannotBeReadSayWhy()
    {
        await SignInAsync(admin: true);
        await ConnectChatAsync();
        _server.ChatIdentity.Refuse = HttpStatusCode.Forbidden;
        Assert.That(await GetPageAsync(ChatPage), Does.Contain("Connect it again"));
    }

    [Test]
    public async Task OnlyAdminsReachTheChatAlerts()
    {
        await SignInAsync(admin: false);
        Assert.That((await _browser.GetAsync(ChatPage)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await _browser.GetAsync($"{ChatPage}/callback?state=x")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ALoginToTheUpgradePageCannotBeFinishedAsTheChatConnectionNorTheOtherWay()
    {
        await SignInAsync(admin: true);
        var upgrade = await _browser.GetAsync($"/upgrade?id=sam.example&host={InvitationCodeServer.Hosts[0]}");
        var upgradeAnswer = new Uri(_server.YouAuthIdentity.Authorize(Location(upgrade))).Query;
        await _browser.GetAsync($"{ChatPage}/callback{upgradeAnswer}");
        Assert.That(await Chat.StatusAsync(), Is.Null);

        var connect = await PostFormAsync($"{ChatPage}/connect", await GetPageAsync(ChatPage), ("identity", Alerts));
        var connectAnswer = new Uri(_server.YouAuthIdentity.Authorize(Location(connect))).Query;
        var asked = _server.YouAuthIdentity.TokenRequests.Count;
        var login = _server.Services.GetRequiredService<YouAuthLogin>();
        var query = HttpUtility.ParseQueryString(connectAnswer);
        var result = await login.CompleteAsync(query["state"], query["public_key"], query["salt"], null, null);
        Assert.That(result.Error, Is.Not.Null);
        Assert.That(_server.YouAuthIdentity.TokenRequests, Has.Count.EqualTo(asked));
        await _browser.GetAsync($"{ChatPage}/callback{connectAnswer}");
        Assert.That((await Chat.StatusAsync())!.Identity, Is.EqualTo(Alerts), "trying it the wrong way did not use it up");
    }

    [Test]
    public async Task WhatTheIdentityIsCalledWithIsNotReadableInTheDatabase()
    {
        await SignInAsync(admin: true);
        await ConnectChatAsync();
        await using var connection = new SqliteConnection($"Data Source={_server.GuardDatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT secrets FROM signup_guard_chat;";
        var stored = (string)(await command.ExecuteScalarAsync())!;
        Assert.That(stored, Does.Not.Contain(Convert.ToBase64String(_server.YouAuthIdentity.Token)).And.Not.Contain(Alerts));
    }

    private const string ChatPage = "/admin/chat";
    private const string Alerts = "alerts.example";

    private ChatAlerts Chat => _server.Services.GetRequiredService<ChatAlerts>();

    private static string Location(HttpResponseMessage response) => response.Headers.Location!.ToString();

    private async Task ConnectChatAsync()
    {
        _server.ChatIdentity.Accept(_server.YouAuthIdentity.Token, _server.YouAuthIdentity.SharedSecret);
        var redirect = await PostFormAsync($"{ChatPage}/connect", await GetPageAsync(ChatPage), ("identity", $" {Alerts.ToUpperInvariant()} "));
        var callback = _server.YouAuthIdentity.Authorize(Location(redirect));
        var done = await _browser.GetAsync(new Uri(callback).PathAndQuery);
        Assert.That(Location(done), Does.StartWith($"{ChatPage}?done="));
    }

    private async Task<string> GetPageAsync(string path = Page)
    {
        var response = await _browser.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), html);
        return html;
    }

    private async Task SignInAsync(bool admin)
    {
        _server.IdentityHosts.Serve(InvitationCodeServer.Hosts[0], Frodo, "free");
        if (admin)
        {
            using var client = _server.ClientWithKey(InvitationCodeServer.CreateKey);
            (await client.PutAsync($"/api/v1/admins/{Frodo}", null)).EnsureSuccessStatusCode();
        }
        var redirect = await _browser.GetAsync($"/upgrade?id={Frodo}&host={InvitationCodeServer.Hosts[0]}");
        var callback = _server.YouAuthIdentity.Authorize(redirect.Headers.Location!.ToString());
        Assert.That((await _browser.GetAsync(new Uri(callback).PathAndQuery)).StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
    }

    private Task<HttpResponseMessage> PostFormAsync(string path, string page, params (string Name, string Value)[] fields) =>
        _browser.PostFormAsync(path, page, fields);
}

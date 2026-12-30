using System.Net;
using System.Net.Http.Json;

namespace Raven.Hosting.Tests;

/// <summary>Registered is what verifying gives, so it cannot be deleted or changed into something verifying cannot give</summary>
public class RegisteredPlanTests
{
    private const string Url = "/api/v1/plans/registered";
    private const string Why = "what people get when they verify";

    private InvitationCodeServer _server = null!;
    private HttpClient _api = null!;

    [SetUp]
    public async Task SetUp()
    {
        _server = new InvitationCodeServer(seedPlans: false);
        _api = _server.ClientWithKey(InvitationCodeServer.CreateKey);
        await CreateAsync();
    }

    [TearDown]
    public void TearDown()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private async Task CreateAsync() => (await _api.PostAsJsonAsync("/api/v1/plans/",
        new PlanRequest("registered", "Registered", 10737418240, true, ForSale: true, Prices: [new(12, 0)])))
        .EnsureSuccessStatusCode();

    private async Task<Plan> NowAsync() => (await _api.GetFromJsonAsync<Plan>(Url))!;

    private static IEnumerable<TestCaseData> Refused()
    {
        yield return Case("deleting it", api => api.DeleteAsync(Url), HttpStatusCode.Conflict);
        yield return Case("taking it off sale", api => api.PatchAsJsonAsync(Url, new { forSale = false }));
        yield return Case("a price above $0", api => api.PutAsJsonAsync(Url + "/prices/12", new { amountCents = 100 }));
        yield return Case("another term above $0", api => api.PutAsJsonAsync(Url + "/prices/1", new { amountCents = 100 }));
        yield return Case("making it a group plan", api => api.PatchAsJsonAsync(Url, new { seats = 2 }));

        static TestCaseData Case(string name, Func<HttpClient, Task<HttpResponseMessage>> change,
            HttpStatusCode status = HttpStatusCode.BadRequest) => new TestCaseData(change, status).SetName($"Refused: {name}");
    }

    [TestCaseSource(nameof(Refused))]
    public async Task WhatWouldBreakVerifyingIsRefused(Func<HttpClient, Task<HttpResponseMessage>> change, HttpStatusCode status)
    {
        var before = await NowAsync();

        var response = await change(_api);

        Assert.That(response.StatusCode, Is.EqualTo(status));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain(Why));
        Assert.That(await NowAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task EverythingElseCanChange()
    {
        var response = await _api.PatchAsJsonAsync(Url, new { name = "Verified", quotaBytes = 5368709120, emailAliases = 3 });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _api.PutAsJsonAsync(Url + "/prices/1", new { amountCents = 0 })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _api.DeleteAsync(Url + "/prices/12")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var now = await NowAsync();
        Assert.That((now.Name, now.QuotaBytes, now.EmailAliases, now.IsRegistered), Is.EqualTo(("Verified", 5368709120, 3, true)));
    }

    [Test]
    public async Task OneThatCostsSomethingCanBePutInOrder()
    {
        using var server = new InvitationCodeServer();
        using var api = server.ClientWithKey(InvitationCodeServer.CreateKey);
        Assert.That((await api.GetFromJsonAsync<Plan>(Url))!.IsRegistered, Is.False, "it is sold for $10 there");

        Assert.That((await api.PatchAsJsonAsync(Url, new { forSale = false })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await api.PutAsJsonAsync(Url + "/prices/12", new { amountCents = 0 })).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await api.PatchAsJsonAsync(Url, new { forSale = true })).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        Assert.That((await api.PatchAsJsonAsync(Url, new { forSale = false })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }
}

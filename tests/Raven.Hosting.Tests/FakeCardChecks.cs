using System.Net;
using System.Text;

namespace Raven.Hosting.Tests;

/// <summary>Mollie, for card checks: every customer has one payment, of this status, by a card of its own</summary>
public sealed class FakeCardChecks : HttpMessageHandler
{
    public string Status { get; set; } = "paid";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var customer = parts[^1] == "payments" ? parts[^2] : "";
        var body = request.Method == HttpMethod.Delete ? ""
            : customer != "" ? $$$"""
                {"_embedded":{"payments":[{"id":"tr_{{{customer}}}","status":"{{{Status}}}","customerId":"{{{customer}}}",
                "mandateId":"mdt_1","amount":{"currency":"USD","value":"0.00"} }]} }
                """
            : $$$"""{"id":"mdt_1","status":"valid","method":"creditcard","details":{"cardFingerprint":"{{{parts[^3]}}}"} }""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }
}

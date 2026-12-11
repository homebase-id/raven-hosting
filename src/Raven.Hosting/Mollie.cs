using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Raven.Hosting;

/// <summary>
/// Card payments through Mollie (README, "Payments"): RavenHosting:Mollie:ApiKey, a <c>test_</c> or <c>live_</c> API
/// key, kept secret; :ProfileId, the website profile's <c>pfl_</c> Id, which is public (the card fields need it). Off
/// with neither, and the checkout stays the test one; startup fails with only one.
/// </summary>
public class MollieOptions
{
    public MollieOptions(string? apiKey, string? profileId)
    {
        ApiKey = apiKey?.Trim() ?? "";
        ProfileId = profileId?.Trim() ?? "";

        if ((ApiKey == "") != (ProfileId == ""))
        {
            throw new InvalidOperationException(
                $"RavenHosting:Mollie is partly configured; missing {(ApiKey == "" ? "ApiKey" : "ProfileId")}");
        }
        if (ApiKey != "" && !ApiKey.StartsWith("test_", StringComparison.Ordinal) &&
            !ApiKey.StartsWith("live_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("RavenHosting:Mollie:ApiKey must be a test_ or live_ API key");
        }
        if (ProfileId != "" && !ProfileId.StartsWith("pfl_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("RavenHosting:Mollie:ProfileId must be a pfl_ profile Id");
        }
    }

    public string ApiKey { get; }
    public string ProfileId { get; }

    public bool Enabled => ApiKey != "";

    /// <summary>A test key: no money moves, and the card fields take Mollie's test cards</summary>
    public bool TestMode => ApiKey.StartsWith("test_", StringComparison.Ordinal);

    public static MollieOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("RavenHosting:Mollie");
        return new(section["ApiKey"], section["ProfileId"]);
    }
}

/// <summary>A payment as Mollie has it</summary>
/// <param name="Status">open, pending, authorized, paid, canceled, expired or failed</param>
/// <param name="CheckoutUrl">Where the payer goes to finish it (3-D Secure); null when there is nothing to do there</param>
public record MolliePayment(string Id, string Status, string? CheckoutUrl, string? FailureReason)
{
    public bool IsPaid => Status == "paid";

    /// <summary>It will never be paid</summary>
    public bool IsFinal => Status is "paid" or "canceled" or "expired" or "failed";
}

/// <summary>
/// The few calls to Mollie's API this service makes: customers, so renewals can charge the card saved with the first
/// payment, and payments. Card numbers never come here: the card fields on the checkout are Mollie's, and give a
/// single-use token instead.
/// </summary>
public class MollieClient(MollieOptions options, IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "mollie";
    private const string Api = "https://api.mollie.com/v2";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>A customer for the identity, to save its card on</summary>
    public async Task<string> CreateCustomerAsync(string identity)
    {
        var customer = await SendAsync<IdOnly>(HttpMethod.Post, "/customers",
            new { name = identity, metadata = new { identity } });
        return customer.Id;
    }

    /// <summary>
    /// The first payment by card, with the token from the card fields. It saves the card on the customer for renewals
    /// (sequenceType first). Usually the payer must still confirm it with their bank: go to its CheckoutUrl.
    /// </summary>
    public Task<MolliePayment> CreateFirstPaymentAsync(string customerId, long amountCents, string description,
        string cardToken, string redirectUrl, string? webhookUrl, object metadata) =>
        CreatePaymentAsync(new
        {
            amount = Amount(amountCents),
            description,
            method = "creditcard",
            cardToken,
            customerId,
            sequenceType = "first",
            redirectUrl,
            webhookUrl,
            metadata,
        });

    /// <summary>A charge on the card the customer saved with its first payment; no one has to be there</summary>
    public Task<MolliePayment> CreateRecurringPaymentAsync(string customerId, long amountCents, string description,
        string? webhookUrl, object metadata) =>
        CreatePaymentAsync(new
        {
            amount = Amount(amountCents),
            description,
            customerId,
            sequenceType = "recurring",
            webhookUrl,
            metadata,
        });

    public async Task<MolliePayment> GetPaymentAsync(string id) =>
        (await SendAsync<PaymentResponse>(HttpMethod.Get, $"/payments/{Uri.EscapeDataString(id)}", null)).ToPayment();

    private async Task<MolliePayment> CreatePaymentAsync(object body) =>
        (await SendAsync<PaymentResponse>(HttpMethod.Post, "/payments", body)).ToPayment();

    // Prices are in US cents
    private static object Amount(long cents) =>
        new { currency = "USD", value = (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture) };

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            // Their errors are problem+json: detail says what was wrong, never the card
            var detail = Read<Problem>(content)?.Detail;
            throw new MollieException(
                $"Mollie {method} {path.Split('/')[1]} returned {detail ?? UpstreamError.Describe(response.StatusCode, content)}");
        }
        return Read<T>(content) ?? throw new MollieException($"Mollie {method} {path.Split('/')[1]} answered unreadably");
    }

    private static T? Read<T>(string content)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(content, Json);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private record IdOnly(string Id);

    private record Problem(string? Detail);

    private record Link(string Href);

    private record Links(Link? Checkout);

    private record PaymentResponse(string Id, string Status, string? FailureReason, Details? Details,
        [property: JsonPropertyName("_links")] Links? Links)
    {
        public MolliePayment ToPayment() =>
            new(Id, Status, Links?.Checkout?.Href, Details?.FailureMessage ?? Details?.FailureReason ?? FailureReason);
    }

    private record Details(string? FailureReason, string? FailureMessage);
}

/// <summary>Mollie refused a call, or could not be reached; the message is for the log</summary>
public class MollieException(string message) : Exception(message);

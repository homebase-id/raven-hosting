using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Raven.Hosting;

/// <summary>
/// Card payments through Mollie (README, "Payments"): RavenHosting:Mollie:ApiKey, a <c>test_</c> or <c>live_</c> API
/// key, kept secret; :ProfileId, the website profile's <c>pfl_</c> Id, which is public. Off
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

    /// <summary>A test key: no money moves, and the card form takes Mollie's test cards</summary>
    public bool TestMode => ApiKey.StartsWith("test_", StringComparison.Ordinal);

    public static MollieOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("RavenHosting:Mollie");
        return new(section["ApiKey"], section["ProfileId"]);
    }
}

/// <summary>A payment as Mollie has it</summary>
/// <param name="Status">open, pending, authorized, paid, canceled, expired or failed</param>
/// <param name="OurId">The payment's Id here, from the metadata we gave it; null when it has none</param>
/// <param name="AmountCents">What it is for, in US cents; null when it is not in dollars</param>
/// <param name="MandateId">The card saved with it, on the customer; null when none was</param>
/// <param name="FailureCode">Mollie's code for why it failed, like insufficient_funds; FailureReason has the words</param>
public record MolliePayment(string Id, string Status, string? FailureReason, long? OurId = null,
    string? CustomerId = null, long? AmountCents = null, string? MandateId = null, bool IsChargedBack = false,
    string? FailureCode = null)
{
    public bool IsPaid => Status == "paid";

    /// <summary>What <see cref="Problem"/> says of one the buyer called off</summary>
    public const string CanceledProblem = "Canceled by the buyer.";

    /// <summary>Why it did not work, to keep and show an admin; null when it did, or Mollie does not say</summary>
    public string? Problem => IsPaid ? null : FailureReason ?? Status switch
    {
        "canceled" => CanceledProblem,
        "expired" => "It ran out before the buyer confirmed it.",
        _ => null,
    };

    /// <summary>Why it failed, for the log: "insufficient_funds (There is not enough money)"</summary>
    public string Why => (FailureCode, FailureReason) switch
    {
        (null, null) => "Mollie gave no reason",
        ({ } code, { } words) when code != words => $"{code} ({words})",
        var (code, words) => code ?? words!,
    };

    /// <summary>It will never be paid</summary>
    public bool IsFinal => Status is "paid" or "canceled" or "expired" or "failed";
}

/// <summary>A card saved on a Mollie customer, as much of it as Mollie shows: never the number</summary>
/// <param name="MandateId">What it is charged by</param>
/// <param name="Label">Its brand, like Visa or Mastercard; null when Mollie does not say</param>
/// <param name="LastDigits">The last four digits of its number; null when Mollie does not say</param>
/// <param name="Expires">The last day it can be charged; null when Mollie does not say</param>
public record MollieCard(string MandateId, string? Label, string? LastDigits, DateOnly? Expires)
{
    /// <summary>"Visa ending 4242", as much as is known</summary>
    public string Name => (Label ?? "Card") + (LastDigits != null ? $" ending {LastDigits}" : "");
}

/// <summary>One try at a checkout with Mollie's new card form (beta)</summary>
/// <param name="ClientAccessToken">What the buyer's browser opens the card form with; only for the buyer</param>
/// <param name="Status">open, completed or expired</param>
public record MollieSession(string Id, string ClientAccessToken, string Status, string? CustomerId = null);

/// <summary>
/// The few calls to Mollie's API this service makes: customers, so renewals can charge the card saved with the first
/// payment, and payments. Card numbers never come here: the card form on the page is Mollie's, in its own frames.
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

    /// <summary>Where the customer is in Mollie's dashboard, as Mollie gives it; null when it gives none</summary>
    public async Task<string?> CustomerDashboardAsync(string customerId) =>
        (await SendAsync<CustomerResponse>(HttpMethod.Get, $"/customers/{Uri.EscapeDataString(customerId)}", null))
        .Links?.Dashboard?.Href;

    /// <summary>Deletes the customer, and any card saved on it; one already gone is fine</summary>
    public async Task DeleteCustomerAsync(string id)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"/customers/{Uri.EscapeDataString(id)}", null);
        }
        catch (MollieException e) when (e.NotFound)
        {
        }
    }

    /// <summary>
    /// The cards saved on the customer that can be charged (valid card mandates), newest first. Mollie keeps the card;
    /// what comes back is only its brand, last four digits and expiry, to show the owner which it is
    /// </summary>
    public async Task<List<MollieCard>> CardsOfAsync(string customerId) =>
        (await SendAsync<MandateList>(HttpMethod.Get, $"/customers/{Uri.EscapeDataString(customerId)}/mandates?limit=50", null))
        .Embedded.Mandates
        .Where(m => m is { Status: "valid", Method: "creditcard" })
        .OrderByDescending(m => m.CreatedAt)
        .Select(m => new MollieCard(m.Id, m.Details?.CardLabel, m.Details?.CardNumber,
            DateOnly.TryParseExact(m.Details?.CardExpiryDate, "yyyy-MM-dd", out var expires) ? expires : null))
        .ToList();

    /// <summary>Takes a saved card off the customer, so it can never be charged again; one already gone is fine</summary>
    public async Task RevokeCardAsync(string customerId, string mandateId)
    {
        try
        {
            await SendAsync(HttpMethod.Delete,
                $"/customers/{Uri.EscapeDataString(customerId)}/mandates/{Uri.EscapeDataString(mandateId)}", null);
        }
        catch (MollieException e) when (e.NotFound)
        {
        }
    }

    /// <summary>What tells the saved card from others, the same each time it is used; null when Mollie does not say</summary>
    public async Task<string?> CardFingerprintAsync(string customerId, string mandateId) =>
        (await SendAsync<MandateResponse>(HttpMethod.Get,
            $"/customers/{Uri.EscapeDataString(customerId)}/mandates/{Uri.EscapeDataString(mandateId)}", null)).Details?.CardFingerprint;

    /// <summary>
    /// A charge on a card saved on the customer: the one given, or else one Mollie picks. No one has to be there
    /// </summary>
    public Task<MolliePayment> CreateRecurringPaymentAsync(string customerId, long amountCents, string description,
        string? webhookUrl, object metadata, string? mandateId = null) =>
        CreatePaymentAsync(new
        {
            amount = Amount(amountCents),
            description,
            customerId,
            mandateId,
            sequenceType = "recurring",
            webhookUrl,
            metadata,
        });

    /// <summary>
    /// A checkout session for a first payment, which saves the card on the customer for renewals (sequenceType first),
    /// for Mollie's card form on the page. Mollie makes the payment itself once the buyer submits the card form, with
    /// this description, webhook and metadata; the session does not say which payment that is.
    /// </summary>
    public Task<MollieSession> CreateSessionAsync(string customerId, long amountCents, string description,
        string redirectUrl, string? webhookUrl, object metadata) =>
        SendAsync<MollieSession>(HttpMethod.Post, "/sessions", new
        {
            amount = Amount(amountCents),
            description,
            lines = new[]
            {
                new
                {
                    type = "digital",
                    description,
                    quantity = 1,
                    unitPrice = Amount(amountCents),
                    totalAmount = Amount(amountCents),
                },
            },
            customerId,
            sequenceType = "first",
            redirectUrl,
            payment = webhookUrl == null ? null : new { webhookUrl },
            metadata,
        });

    public Task<MollieSession> GetSessionAsync(string id) =>
        SendAsync<MollieSession>(HttpMethod.Get, $"/sessions/{Uri.EscapeDataString(id)}", null);

    /// <summary>The customer's latest payments, newest first</summary>
    public async Task<List<MolliePayment>> PaymentsOfAsync(string customerId) =>
        (await SendAsync<PaymentList>(HttpMethod.Get, $"/customers/{Uri.EscapeDataString(customerId)}/payments?limit=50",
            null)).Embedded.Payments.Select(p => p.ToPayment()).ToList();

    /// <summary>Gives the amount back to whoever paid, in full: Mollie's <c>re_</c> Id</summary>
    public async Task<string> RefundAsync(string paymentId, long amountCents, string description) =>
        (await SendAsync<IdOnly>(HttpMethod.Post, $"/payments/{Uri.EscapeDataString(paymentId)}/refunds",
            new { amount = Amount(amountCents), description })).Id;

    /// <summary>The refunds Mollie has for a payment that are not canceled or failed: their <c>re_</c> Ids</summary>
    public async Task<List<string>> RefundsOfAsync(string paymentId) =>
        (await SendAsync<RefundList>(HttpMethod.Get, $"/payments/{Uri.EscapeDataString(paymentId)}/refunds", null))
        .Embedded.Refunds.Where(r => r.Status is not ("canceled" or "failed")).Select(r => r.Id).ToList();

    public async Task<MolliePayment> GetPaymentAsync(string id) =>
        (await SendAsync<PaymentResponse>(HttpMethod.Get, $"/payments/{Uri.EscapeDataString(id)}", null)).ToPayment();

    private async Task<MolliePayment> CreatePaymentAsync(object body) =>
        (await SendAsync<PaymentResponse>(HttpMethod.Post, "/payments", body)).ToPayment();

    // Prices are in US cents
    private static object Amount(long cents) =>
        new { currency = "USD", value = (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture) };

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body) =>
        Read<T>(await SendAsync(method, path, body)) ??
        throw new MollieException($"Mollie {method} {path.Split('/')[1]} answered unreadably");

    private async Task<string> SendAsync(HttpMethod method, string path, object? body)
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
                $"Mollie {method} {path.Split('/')[1]} returned {detail ?? UpstreamError.Describe(response.StatusCode, content)}",
                response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone);
        }
        return content;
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

    private record RefundList([property: JsonPropertyName("_embedded")] EmbeddedRefunds Embedded);

    private record EmbeddedRefunds(List<RefundResponse> Refunds);

    private record RefundResponse(string Id, string Status);

    private record Problem(string? Detail);

    private record Link(string Href);

    private record CustomerResponse([property: JsonPropertyName("_links")] CustomerLinks? Links);

    private record CustomerLinks(Link? Dashboard);

    private record Money(string Currency, string Value);

    private record PaymentList([property: JsonPropertyName("_embedded")] EmbeddedPayments Embedded);

    private record EmbeddedPayments(List<PaymentResponse> Payments);

    private record PaymentResponse(string Id, string Status, string? FailureReason, Details? Details, string? CustomerId,
        Money? Amount, Money? AmountChargedBack, string? MandateId, JsonElement? Metadata)
    {
        public MolliePayment ToPayment() =>
            new(Id, Status, Details?.FailureMessage ?? Details?.FailureReason ?? FailureReason,
                OurId, CustomerId, Cents(Amount), MandateId, Cents(AmountChargedBack) > 0,
                Details?.FailureReason ?? FailureReason);

        private long? OurId =>
            Metadata is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("payment", out var id) &&
            id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var value)
                ? value
                : null;

        private static long? Cents(Money? amount) =>
            amount is { Currency: "USD" } &&
            decimal.TryParse(amount.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
                ? (long)(value * 100)
                : null;
    }

    private record MandateResponse(MandateDetails? Details);

    private record MandateList([property: JsonPropertyName("_embedded")] EmbeddedMandates Embedded);

    private record EmbeddedMandates(List<Mandate> Mandates);

    private record Mandate(string Id, string Status, string Method, DateTimeOffset CreatedAt, MandateDetails? Details);

    private record MandateDetails(string? CardFingerprint, string? CardLabel, string? CardNumber, string? CardExpiryDate);

    private record Details(string? FailureReason, string? FailureMessage);
}

/// <summary>Mollie refused a call, or could not be reached; the message is for the log</summary>
public class MollieException(string message, bool notFound = false) : Exception(message)
{
    /// <summary>
    /// Whether an exception means Mollie could not be asked just now, or said no: what callers catch to try again later or
    /// say so, rather than fail the request
    /// </summary>
    public static bool IsUnreachable(Exception e) => e is MollieException or HttpRequestException or TaskCanceledException;

    /// <summary>Mollie has no such thing</summary>
    public bool NotFound { get; } = notFound;
}

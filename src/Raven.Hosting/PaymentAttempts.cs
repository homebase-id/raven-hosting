namespace Raven.Hosting;

/// <summary>How a try at paying by card, or at a $0 card check, came out, as an admin reads it</summary>
public enum AttemptResult
{
    Paid,
    Waiting,

    /// <summary>The card form was opened, and never sent</summary>
    NotFinished,
    Failed,

    /// <summary>The buyer called it off</summary>
    Canceled,

    /// <summary>The card form was sent, but Mollie made no payment</summary>
    GotNowhere,

    /// <summary>Mollie has the money, but it was not applied to anything (it is also under "Needs a person")</summary>
    NotApplied,
    Refunded,
}

/// <param name="What">What it was for: "Veterans, $50 / year"</param>
/// <param name="Why">What went wrong, in words; null when nothing did</param>
/// <param name="MollieId">Mollie's payment, if it made one</param>
/// <param name="SessionId">Mollie's checkout session, for one with the card form: what Mollie can look it up by</param>
public record PaymentAttempt(long At, string Identity, string What, long AmountCents, AttemptResult Result, string? Why,
    string? MollieId, string? SessionId)
{
    /// <summary>Someone wanted to pay and could not</summary>
    public bool IsProblem => Result is AttemptResult.Failed or AttemptResult.GotNowhere;

    public (string Text, string Tone) Tag => Result switch
    {
        AttemptResult.Paid => (AmountCents == 0 ? "worked" : "paid", "good"),
        AttemptResult.Waiting => ("waiting", "warn"),
        AttemptResult.NotFinished => ("not finished", "plain"),
        AttemptResult.Failed => ("failed", "bad"),
        AttemptResult.Canceled => ("canceled", "plain"),
        AttemptResult.GotNowhere => ("got nowhere", "bad"),
        AttemptResult.NotApplied => ("paid, not applied", "bad"),
        _ => ("refunded", "plain"),
    };

    private const string NoPayment = "They sent the card form, but Mollie made no payment. Nothing was charged.";
    private const string NoReason = "Mollie gave no reason.";

    public static PaymentAttempt Of(CardPayment payment, IReadOnlyDictionary<string, string> planNames)
    {
        var result = payment switch
        {
            { Status: CardPayment.Refunded } => AttemptResult.Refunded,
            { AppliedAt: not null } => AttemptResult.Paid,
            { Status: "paid" } => AttemptResult.NotApplied,
            { StuckAt: not null, MollieId: null } => AttemptResult.GotNowhere,
            // A session that ran out with no payment on it was only looked at
            { Status: "expired", MollieId: null, Problem: null } => AttemptResult.NotFinished,
            { Status: "canceled" } or { Status: "expired", Problem: MolliePayment.CanceledProblem } => AttemptResult.Canceled,
            _ when CardPayment.FailedStatuses.Contains(payment.Status) => AttemptResult.Failed,
            { Status: "new", SessionId: not null, SubmittedAt: null } => AttemptResult.NotFinished,
            _ => AttemptResult.Waiting,
        };
        var what = payment.Kind switch
        {
            PaymentKind.Card => "Saving a card",
            PaymentKind.Invoice => $"Invoice {InvoiceView.NumberOf(payment.InvoiceId ?? 0)}{(payment.SavedCard ? ", saved card" : "")}",
            _ => $"{planNames.GetValueOrDefault(payment.PlanId, payment.PlanId)}, {payment.Price.Text}",
        };
        return new PaymentAttempt(payment.CreatedAt, payment.Identity, what, payment.AmountCents, result, WhyOf(result, payment.Problem),
            payment.MollieId, payment.SessionId);
    }

    public static PaymentAttempt Of(CardCheck check)
    {
        var result = check switch
        {
            { Status: CardCheckStatus.Verified } => AttemptResult.Paid,
            { Status: CardCheckStatus.CardUsed } => AttemptResult.Failed,
            { MollieId: not null, Problem: MolliePayment.CanceledProblem } => AttemptResult.Canceled,
            { MollieId: not null } => AttemptResult.Failed,
            { StuckAt: not null } => AttemptResult.GotNowhere,
            { Status: CardCheckStatus.Open, SubmittedAt: not null } => AttemptResult.Waiting,
            _ => AttemptResult.NotFinished,
        };
        return new PaymentAttempt(check.CreatedAt, check.Identity, "Card check", 0, result,
            check.Status == CardCheckStatus.CardUsed
                ? $"The card works, but has verified {VerificationService.IdentitiesPerCard} identities already."
                : WhyOf(result, check.Problem),
            check.MollieId, check.SessionId);
    }

    private static string? WhyOf(AttemptResult result, string? problem) => result switch
    {
        AttemptResult.GotNowhere => NoPayment,
        AttemptResult.Failed => problem ?? NoReason,
        AttemptResult.NotApplied => problem,
        _ => null,
    };
}

/// <summary>Every try at paying by card and every $0 card check, for the admin pages</summary>
public class PaymentAttempts(PaymentStore payments, VerificationStore checks, PlanStore plans, MollieOptions mollie, TimeProvider time)
{
    /// <summary>Those of the last days, newest first</summary>
    public async Task<List<PaymentAttempt>> LatestAsync(int days)
    {
        var since = time.GetUtcNow().AddDays(-days).ToUnixTimeMilliseconds();
        var names = (await plans.ListAsync()).ToDictionary(p => p.Id, p => p.Name);
        return [.. (await payments.SinceAsync(since)).Select(p => PaymentAttempt.Of(p, names))
            .Concat((await checks.ChecksSinceAsync(mollie.TestMode, since)).Select(PaymentAttempt.Of))
            .OrderByDescending(a => a.At)];
    }

    /// <summary>The identity's $0 card checks, newest first</summary>
    public async Task<List<PaymentAttempt>> ChecksOfAsync(string identity) =>
        [.. (await checks.ChecksOfAsync(identity, mollie.TestMode)).Select(PaymentAttempt.Of)];
}

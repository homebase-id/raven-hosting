namespace Homebase.SignupGuard;

/// <summary>Something the team should know: a cap filling up, a changed limit, a guard that is not set up</summary>
/// <param name="Event">e.g. daily_cap_half. These and the field names never change once shipped: others read them.</param>
/// <param name="Fields">What it is about, in the order to show it; counts and network numbers, never a visitor's
/// address, email or name, except in the news, which is not logged</param>
public sealed record GuardAlert(string Event, IReadOnlyList<(string Name, string Value)> Fields)
{
    public const string DailySummary = "daily_summary";
    public const string WeeklySummary = "weekly_summary";
    public const string Milestone = "milestone";

    // For the chat group only, as they say who (SignupGuardNews)
    public const string NewIdentity = "new_identity";
    public const string NewIdentitiesMany = "new_identities_many";
    public const string Purchase = "purchase";
    public const string PurchasesMany = "purchases_many";
    public const string CardVerified = "card_verified";
    public const string CardsVerifiedMany = "cards_verified_many";
    public const string PaymentStuck = "payment_stuck";
    public const string PaymentsStuckMany = "payments_stuck_many";

    /// <summary>How it is going, not something to act on: it has a log marker of its own</summary>
    public bool IsReport => Event is DailySummary or WeeklySummary or Milestone;

    /// <summary>event=daily_cap_half count=250 cap=500 ...; a value with a space in it is in quotes</summary>
    public override string ToString() =>
        string.Join(' ', Fields.Prepend(("event", Event)).Select(f =>
            f.Item2.Contains(' ') ? $"{f.Item1}=\"{f.Item2.Replace("\"", "'")}\"" : $"{f.Item1}={f.Item2}"));
}

/// <summary>
/// Somewhere alerts go besides the log, e.g. an identity over chat. Give the guard as many as there are.
/// </summary>
/// <remarks>
/// Called after the sign-up is answered, so a slow one holds nobody up. One that throws, or takes over
/// <see cref="SignupGuardService.RecipientPatience"/>, is logged and not tried again: the log line is the record.
/// </remarks>
public interface IGuardAlertRecipient
{
    Task SendAsync(GuardAlert alert, CancellationToken cancellationToken);
}

namespace Homebase.SignupGuard.Chat;

/// <param name="Name">What it is stored by; never changes once shipped</param>
/// <param name="Label">What an admin reads</param>
/// <param name="Fields">The alert's fields it shows</param>
public sealed record ChatDetail(string Name, string Label, IReadOnlyList<string> Fields);

/// <param name="Name">What it is stored by; never changes once shipped</param>
/// <param name="Label">What an admin reads</param>
/// <param name="Events">The alerts it is about</param>
/// <param name="Details">What of them can be left out</param>
/// <param name="Hint">When it is posted, and what it says, in a sentence</param>
public sealed record ChatKind(string Name, string Label, IReadOnlyList<string> Events, IReadOnlyList<ChatDetail> Details, string Hint = "")
{
    public string NameOf(ChatDetail detail) => $"{Name}.{detail.Name}";
}

/// <summary>What an admin can choose to have posted in the chat group. Everything is, until they turn it off.</summary>
public static class ChatChoices
{
    // An alert with no kind of its own is one of the guard's
    private const string Guard = "guard";

    public static readonly IReadOnlyList<ChatKind> Kinds =
    [
        new("new_identity", "New identities", [GuardAlert.NewIdentity, GuardAlert.NewIdentitiesMany],
        [
            new("identity", "Its name, with a link to its admin page", ["identity", "link"]),
            new("plan", "Plan and storage", ["plan"]),
            new("code", "Invitation code, and its uses left", ["code", "uses_left"]),
            new("code_from", "Who the code is from", ["code_from"]),
            new("server", "Server it signed up on", ["server", "test"]),
        ], "Each one, five minutes after it signs up."),
        new("purchase", "Plans bought", [GuardAlert.Purchase, GuardAlert.PurchasesMany],
        [
            new("identity", "Who bought it, with a link to their admin page", ["identity", "link"]),
            new("plan", "Plan, and the one before", ["plan", "was"]),
            new("price", "Price and term", ["price"]),
            new("paid_by", "How it was paid", ["paid_by"]),
        ], "Each purchase or change of plan. Renewals are not posted."),
        new("card_verified", "Card verifications", [GuardAlert.CardVerified, GuardAlert.CardsVerifiedMany],
        [
            new("identity", "Who it is, with a link to their admin page", ["identity", "link"]),
        ], "Each identity verified by a $0 card check. Nothing about the card is posted."),
        new("payment_stuck", "Stuck card payments", [GuardAlert.PaymentStuck, GuardAlert.PaymentsStuckMany],
        [
            new("identity", "Whose it is, with a link to their admin page", ["identity", "link"]),
            new("what", "What it was for", ["what"]),
        ], "Someone sent the card form, but Mollie made no payment, so nothing was charged. At most once an hour per identity."),
        new("abuse_report", "Abuse reports", ["abuse_report", "abuse_reports_many"], [],
            "Each new report: its number and where to read it, never what was written."),
        new("daily_summary", "Daily summary", [GuardAlert.DailySummary], [],
            "At 13:00 UTC: yesterday's new identities, and whether anything needs a look. A day without one means something is wrong."),
        new("weekly_summary", "Weekly summary", [GuardAlert.WeeklySummary], [],
            "On Mondays: last week's new identities and its busiest day."),
        new("milestone", "Milestones", [GuardAlert.Milestone], [],
            "When the total of new identities reaches 10, 25, 50, 100, 250, 500, 1,000 and so on."),
        new(Guard, "Sign-up guard alerts", [], [],
            "Caps half full or full, a limit changed or reset, the guard turned on or off, and set-up problems."),
    ];

    /// <summary>Every name that can be turned off</summary>
    public static IEnumerable<string> Names => Kinds.SelectMany(k => k.Details.Select(k.NameOf).Prepend(k.Name));

    /// <summary>The alert with only what is to be shown of it; null when it is not to be posted</summary>
    internal static GuardAlert? Shown(GuardAlert alert, IReadOnlySet<string> hidden)
    {
        // Without this one they would find out by the alerts having stopped
        if (alert.Event == ChatAlerts.EndingEvent)
        {
            return alert;
        }
        var kind = Kinds.FirstOrDefault(k => k.Events.Contains(alert.Event)) ?? Kinds.Single(k => k.Name == Guard);
        if (hidden.Contains(kind.Name))
        {
            return null;
        }
        var left = kind.Details.Where(d => hidden.Contains(kind.NameOf(d))).SelectMany(d => d.Fields).ToHashSet();
        return alert with { Fields = [.. alert.Fields.Where(f => !left.Contains(f.Name))] };
    }
}

namespace Homebase.SignupGuard.Chat;

/// <param name="Name">What it is stored by; never changes once shipped</param>
/// <param name="Label">What an admin reads</param>
/// <param name="Fields">The alert's fields it shows</param>
public sealed record ChatDetail(string Name, string Label, IReadOnlyList<string> Fields);

/// <param name="Name">What it is stored by; never changes once shipped</param>
/// <param name="Label">What an admin reads</param>
/// <param name="Events">The alerts it is about</param>
/// <param name="Details">What of them can be left out</param>
public sealed record ChatKind(string Name, string Label, IReadOnlyList<string> Events, IReadOnlyList<ChatDetail> Details)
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
        new("new_identity", "Each new identity", [GuardAlert.NewIdentity, GuardAlert.NewIdentitiesMany],
        [
            new("identity", "Its name, with a link to its admin page", ["identity", "link"]),
            new("plan", "Plan and storage", ["plan"]),
            new("code", "Invitation code, and its uses left", ["code", "uses_left"]),
            new("code_from", "Who the code is from", ["code_from"]),
            new("server", "Server it signed up on", ["server", "test"]),
        ]),
        new("purchase", "Each plan bought", [GuardAlert.Purchase, GuardAlert.PurchasesMany],
        [
            new("identity", "Who bought it, with a link to their admin page", ["identity", "link"]),
            new("plan", "Plan, and the one before", ["plan", "was"]),
            new("price", "Price and term", ["price"]),
            new("paid_by", "How it was paid", ["paid_by"]),
        ]),
        new("card_verified", "Each identity verified by a card check", [GuardAlert.CardVerified, GuardAlert.CardsVerifiedMany],
        [
            new("identity", "Who it is, with a link to their admin page", ["identity", "link"]),
        ]),
        new("payment_stuck", "Each card payment that got nowhere: sent, but Mollie made no payment", [GuardAlert.PaymentStuck, GuardAlert.PaymentsStuckMany],
        [
            new("identity", "Whose it is, with a link to their admin page", ["identity", "link"]),
            new("what", "What it was for", ["what"]),
        ]),
        new("abuse_report", "New abuse reports", ["abuse_report", "abuse_reports_many"], []),
        new("daily_summary", "Daily summary, which says whether all is well", [GuardAlert.DailySummary], []),
        new("weekly_summary", "Weekly summary", [GuardAlert.WeeklySummary], []),
        new("milestone", "Milestones", [GuardAlert.Milestone], []),
        new(Guard, "Sign-up guard alerts: caps filling up, changed limits, problems", [], []),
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

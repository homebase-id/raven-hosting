using System.Text.RegularExpressions;

namespace Raven.Hosting;

/// <summary>
/// What happens to Mollie's card form in the buyer's browser (checkout-embedded.js), which nothing here would hear of
/// otherwise: that it was sent, or that it did not load. Only for the log, and to notice a card form that was sent and that
/// Mollie made no payment for. Never anything of the card, which the page itself cannot see.
/// </summary>
public static partial class CardFormEvents
{
    public const string Path = "/upgrade/card-form-event";
    private const int MostText = 300;

    public static void Map(WebApplication app) =>
        app.MapPost(Path, async (HttpContext context, IFormCollection form, UpgradeOptions options, UpgradeSession session,
            PaymentStore payments, VerificationService verifications, TimeProvider time, ILogger<CardPayment> logger) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return Results.Unauthorized();
            }

            var page = (string?)form["page"] ?? "";
            var kind = page == VerifyPages.Session ? "card check"
                : page == $"{UpgradePage.Root}/checkout/session" ? PaymentKind.Purchase
                : page == $"{AccountPages.Root}/card/session" ? PaymentKind.Card
                : page.StartsWith($"{AccountPages.Root}/invoices/", StringComparison.Ordinal) ? PaymentKind.Invoice
                : null;
            if (kind == null)
            {
                return Results.BadRequest();
            }

            switch ((string?)form["event"])
            {
                case "submitted":
                    var id = kind == "card check"
                        ? await verifications.SubmittedAsync(signedIn.Identity)
                        : await payments.SetSubmittedAsync(signedIn.Identity, kind, time.GetUtcNow().ToUnixTimeMilliseconds());
                    logger.LogInformation("Card form sent by {identity}: {kind} {id}", signedIn.Identity, kind, id);
                    return Results.NoContent();
                case "not-loaded":
                    logger.LogWarning("Card form did not load for {identity}, {kind}: {problem} ({browser})", signedIn.Identity, kind,
                        Clean(form["problem"]), Clean(context.Request.Headers.UserAgent));
                    return Results.NoContent();
                default:
                    return Results.BadRequest();
            }
        });

    // It comes from a browser: one line, not long, and no long number, whatever it may be
    private static string Clean(string? text)
    {
        var line = LongNumber().Replace(NotPlain().Replace(text ?? "", " "), "#");
        return line.Length > MostText ? line[..MostText] : line;
    }

    [GeneratedRegex(@"[\p{C}\p{Zl}\p{Zp}]+")]
    private static partial Regex NotPlain();

    [GeneratedRegex(@"\d(?:[ -]?\d){7,}")]
    private static partial Regex LongNumber();
}

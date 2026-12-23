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
            PaymentStore payments, VerificationStore checks, PerIdentity limits, TimeProvider time, ILogger<CardPayment> logger) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return Results.Unauthorized();
            }

            // Anyone signed in can post here
            if (limits.Events(signedIn.Identity) != Allowed.Yes)
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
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
                    var now = time.GetUtcNow().ToUnixTimeMilliseconds();
                    var isTheirs = long.TryParse(form["attempt"], out var id) && (kind == "card check"
                        ? await checks.SetSubmittedAsync(id, signedIn.Identity, now)
                        : await payments.SetSubmittedAsync(id, signedIn.Identity, now));
                    if (isTheirs)
                    {
                        logger.LogInformation("Card form sent by {identity}: {kind} {id}", signedIn.Identity, kind, id);
                    }
                    else
                    {
                        logger.LogWarning("Card form sent by {identity}, but its {kind} is over, or unknown: {id}", signedIn.Identity, kind, id);
                    }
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

/// <summary>What Mollie's card form opens with in the buyer's browser</summary>
/// <param name="Id">The payment's Id here, or the card check's: the page says it when it tells how the form fares</param>
public record CardFormSession(long Id, string ClientAccessToken);

/// <summary>Whether something is seen for the first time, by its Id. In memory, so after a restart once more</summary>
public sealed class OnceEach
{
    private const int Most = 10_000;
    private readonly HashSet<string> _seen = [];

    public bool IsFirst(string id)
    {
        lock (_seen)
        {
            if (_seen.Count >= Most)
            {
                _seen.Clear();
            }
            return _seen.Add(id);
        }
    }
}

/// <summary>How much one identity can cause in an hour, so none can fill the log or the chat group for the rest</summary>
public sealed class PerIdentity(TimeProvider time)
{
    public const int MostEventsPerHour = 30;
    private const int MostIdentities = 10_000;

    private readonly Dictionary<string, HourlyAllowance> _events = [];
    private readonly Dictionary<string, HourlyAllowance> _stuck = [];

    /// <summary>What its browser tells of the card form</summary>
    public Allowed Events(string identity) => Next(_events, identity, MostEventsPerHour);

    /// <summary>A payment of its that got nowhere, told to the chat group</summary>
    public Allowed Stuck(string identity) => Next(_stuck, identity, 1);

    private Allowed Next(Dictionary<string, HourlyAllowance> of, string identity, int most)
    {
        lock (of)
        {
            if (!of.TryGetValue(identity, out var allowance))
            {
                if (of.Count >= MostIdentities)
                {
                    of.Clear();
                }
                of[identity] = allowance = new HourlyAllowance(most, time);
            }
            return allowance.Next();
        }
    }
}

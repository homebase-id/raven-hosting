using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Raven.Hosting.Components;

namespace Raven.Hosting;

/// <summary>
/// Who is signed in to the upgrade page: an identity whose owner proved it with YouAuth, the host it was last seen
/// on, and the name on its public profile card when it signed in. In a data-protected, time-limited cookie for the whole site, so the landing page knows them too.
/// </summary>
public class UpgradeSession(IDataProtectionProvider dataProtection, YouAuthLoginStore store, TimeProvider time,
    ILogger<UpgradeSession> logger)
{
    public const string CookieName = "raven_upgrade";

    /// <summary>How long someone stays signed in after their last visit</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    /// <summary>How long the admin pages open after signing in, however often they are used</summary>
    public static readonly TimeSpan AdminLifetime = TimeSpan.FromDays(7);

    // Kept with the request: that it signed them out, and the session it is to write again
    private const string SignedOutItem = "raven-signed-out";
    private const string WriteAgainItem = "raven-session-again";

    // A visit renews the cookie once it is this old, rather than on every request
    private static readonly TimeSpan RenewAfter = TimeSpan.FromDays(1);

    private readonly ITimeLimitedDataProtector _protector =
        dataProtection.CreateProtector("upgrade-session").ToTimeLimitedDataProtector();

    /// <param name="SignedInAt">When the sign-in began that proved the owner is them, in unix ms; renewing the cookie leaves it</param>
    public record Data(string Identity, string? Host, string? Name = null, long? SignedInAt = null);

    // Signed in too long ago for the admin pages, which want it done again
    private bool IsTooOldForAdmin(Data data) =>
        data.SignedInAt is not { } at || time.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(at) >= AdminLifetime;

    /// <summary>Whether they have to sign in, again too, before going on to the page after (<see cref="UpgradePage.NextPath"/>)</summary>
    public bool MustSignInFor(string? next, [NotNullWhen(false)] Data? data) =>
        data == null || next == UpgradePage.NextAdmin && IsTooOldForAdmin(data);

    /// <summary>The signed-in identity; null when there is no cookie, it expired or was tampered with, or they signed
    /// out since, in any browser</summary>
    public Data? Read(HttpContext context)
    {
        if (context.Items.ContainsKey(SignedOutItem))
        {
            return null;
        }

        var cookie = context.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(cookie))
        {
            return null;
        }

        try
        {
            var data = JsonSerializer.Deserialize<Data>(_protector.Unprotect(cookie, out var expires));
            if (data == null || HasSignedOutSince(data))
            {
                return null;
            }
            // Renewed while in use: it runs from the last visit, not from signing in
            if (expires - DateTimeOffset.UtcNow < Lifetime - RenewAfter && !context.Response.HasStarted)
            {
                WriteAgain(context, data);
            }
            return data;
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Signs them in, in this browser</summary>
    public void Write(HttpContext context, Data data) =>
        context.Response.Cookies.Append(CookieName, _protector.Protect(JsonSerializer.Serialize(data), Lifetime), Options());

    /// <summary>
    /// Writes the session they have again, to renew it or with something new in it. Only as the answer is sent, which can
    /// be long after it was asked for: not when they signed out meanwhile, as they may be signed in again by now. What
    /// plan-now.js asks for, the slowest, never does
    /// </summary>
    public void WriteAgain(HttpContext context, Data data)
    {
        if (UpgradePage.WantsPlanNow(context))
        {
            return;
        }

        var first = !context.Items.ContainsKey(WriteAgainItem);
        context.Items[WriteAgainItem] = data;
        if (first)
        {
            context.Response.OnStarting(() =>
            {
                var latest = (Data)context.Items[WriteAgainItem]!;
                if (!context.Items.ContainsKey(SignedOutItem) && !HasSignedOutSince(latest))
                {
                    Write(context, latest);
                }
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>Whether they have signed out since this sign-in began: it is refused then</summary>
    public bool HasSignedOutSince(Data data) => (data.SignedInAt ?? 0) <= store.SignedOutAt(data.Identity);

    /// <summary>
    /// Signs them out in every browser: a copy of the cookie is refused from now on, and so is one written by an answer
    /// that was still on its way
    /// </summary>
    /// <param name="shown">Who the page they did it on said is signed in. Nobody is signed out when that is someone else by now</param>
    /// <returns>Kept is false when it could not be: then only this browser is signed out. Other is who is signed in instead</returns>
    public async Task<(bool Kept, string? Other)> SignOutAsync(HttpContext context, string shown)
    {
        var kept = true;
        try
        {
            if (Read(context) is { } data)
            {
                if (shown != "" && data.Identity != shown)
                {
                    return (true, data.Identity);
                }
                await store.SignOutAsync(data.Identity, time.GetUtcNow().ToUnixTimeMilliseconds());
            }
        }
        catch (SqliteException e)
        {
            logger.LogError(e, "Could not keep that someone signed out: only the browser they did it in is");
            kept = false;
        }
        // The page this answers with, if any, is for someone signed out
        context.Items[SignedOutItem] = true;
        context.Response.Cookies.Delete(CookieName, Options());
        return (kept, null);
    }

    private static CookieOptions Options() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = Lifetime,
    };
}

/// <summary>
/// Where the upgrade page's stylesheet is, with a version from its content: its URL changes when it does, so browsers
/// can keep it for a year
/// </summary>
public static class SiteAssets
{
    private const string StylesheetPath = "/assets/site.css";
    private const string AdminStylesheetPath = "/assets/admin.css";

    public static string Stylesheet { get; private set; } = StylesheetPath;

    /// <summary>The admin pages' stylesheet (Tailwind, built by build-admin-css.sh)</summary>
    public static string AdminStylesheet { get; private set; } = AdminStylesheetPath;

    public static void Load(IWebHostEnvironment environment)
    {
        Stylesheet = Versioned(environment, StylesheetPath);
        AdminStylesheet = Versioned(environment, AdminStylesheetPath);
    }

    private static string Versioned(IWebHostEnvironment environment, string path)
    {
        using var css = environment.WebRootFileProvider.GetFileInfo(path.TrimStart('/')).CreateReadStream();
        return $"{path}?v={Convert.ToHexStringLower(SHA256.HashData(css))[..12]}";
    }
}

/// <summary>
/// The page where an owner gets a bigger plan (README, "Upgrade page"). The owner console sends them to
/// <c>/upgrade?id=&lt;identity&gt;&amp;host=&lt;provisioning domain&gt;</c>; they sign in with YouAuth, then go
/// through four steps: choose a plan (from the plans marked for sale), confirm it, checkout, and done. The checkout takes
/// a card through Mollie (<see cref="PaymentService"/>), or is a test one while Mollie is off; paid, it makes a purchase
/// grant, which sets the plan, and what it gives, on the identity's host. The pages are Razor components (Components/), rendered on the server.
/// </summary>
public static class UpgradePage
{
    public const string Root = "/upgrade";

    // The plan chosen before signing in, kept across the trip to the identity and back
    private const string NextPlanCookie = "raven_next_plan";

    // With a sign-in's state after it: that sign-in was begun in this browser. One each, so two tabs can both sign in
    private const string BegunCookie = "raven_sign_in_";

    // The $0 plan someone verifies with a card for. Apart from the one above, as they may have to sign in again meanwhile
    private const string VerifyForCookie = "raven_verify_for";

    /// <summary>
    /// The value of next (on /sign-in and here) that goes on to the admin pages after signing in, kept across the
    /// trip like a plan, in place of one
    /// </summary>
    public const string NextAdmin = "admin";

    /// <summary>The value of next that goes on to the owner's own page, /account</summary>
    public const string NextAccount = "account";

    /// <summary>The value of next that goes on to the owner's billing page, /account/billing</summary>
    public const string NextBilling = "billing";

    /// <summary>The value of next that goes on to verifying with a card: the offer page first, so
    /// they see why (the public page button on their Homebase adds &amp;next=verify to its upgrade link)</summary>
    public const string NextVerify = "verify";

    /// <summary>The value of next that goes back to one of the owner's invoices: invoices/&lt;id&gt;</summary>
    public static string NextInvoice(long id) => $"invoices/{id}";

    /// <summary>The value of next that goes back to a join link: join/&lt;token&gt;</summary>
    public static string NextJoin(string token) => $"join/{token}";

    /// <summary>
    /// Where a value of next goes after signing in: the admin pages, /account, billing, an invoice, or a join link; null
    /// for anything else
    /// (a plan Id, which goes on to confirming it, or nothing)
    /// </summary>
    public static string? NextPath(string? next) => next switch
    {
        NextAdmin => AdminPages.Root,
        NextAccount => AccountPages.Root,
        NextBilling => AccountPages.BillingPath,
        NextVerify => VerifyPages.Root,
        _ when next != null && next.StartsWith("join/", StringComparison.Ordinal) &&
               System.Text.RegularExpressions.Regex.IsMatch(next[5..], "^[A-Za-z0-9_-]{20,64}$") => "/" + next,
        _ when next != null && next.StartsWith("invoices/", StringComparison.Ordinal) &&
               System.Text.RegularExpressions.Regex.IsMatch(next[9..], "^[0-9]{1,18}$") => $"{AccountPages.Root}/{next}",
        _ => null,
    };

    /// <summary>
    /// Where "Back to your Homebase" goes once the plan is changed. The one place to change it.
    /// </summary>
    public static string ReturnUrl(string identity) => $"https://{identity}/owner/settings/plan";

    public static bool SamePlan(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether owners can buy it: marked for sale, with a price</summary>
    public static bool IsForSale(Plan plan) => plan.ForSale && plan.Prices.Count > 0;

    /// <param name="months">The term to have chosen there; the plan's shortest when none is given</param>
    public static string ConfirmUrl(string planId, int? months = null) =>
        $"{Root}/confirm?plan={Uri.EscapeDataString(planId)}{MonthsQuery(months)}";

    internal static string MonthsQuery(int? months) => months == null ? "" : $"&months={months}";

    // The plan chosen before signing in, and its term if one was, as NextPlanCookie keeps them: "1tb" or "1tb:12"
    private static string NextPlan(string planId, int? months) => months == null ? planId : $"{planId}:{months}";

    private static string? NextPlanUrl(string? next)
    {
        var parts = next?.Split(':') ?? [];
        return parts.Length is 1 or 2 && PlanIds.IsValid(parts[0])
            ? ConfirmUrl(parts[0], parts.Length == 2 && int.TryParse(parts[1], out var months) ? months : null)
            : null;
    }

    public static void Map(WebApplication app)
    {
        SiteAssets.Load(app.Environment);

        app.MapGet("/.well-known/youauth-client.json", (UpgradeOptions options) =>
            options.Enabled
                ? Results.Json(new { name = options.DisplayName, redirect_uris = new[] { options.CallbackUrl } })
                : Results.NotFound());

        var page = app.MapGroup(Root);

        // Step 1, choose. id and host are hints anyone can write into a link: id only says whom to sign in, host is
        // used only if it is a host this service knows. plan, from the landing page, goes straight to confirming it
        page.MapGet("", async (HttpContext context, string? id, string? host, string? plan, int? months, string? next, UpgradeOptions options,
            UpgradeSession session, YouAuthLogin login, PlanService plans, PlanStore planStore, PlanHosts hosts,
            VerificationService verifications, SubscriptionService subscriptions, IdentityPing ping) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var chosen = await planStore.GetAsync(plan) is { } p && IsForSale(p) ? p : null;
            var requested = string.IsNullOrWhiteSpace(id) ? null : DomainNames.Normalize(id);
            if (!string.IsNullOrWhiteSpace(id) && requested == null)
            {
                return Show<SignInPage>(new
                {
                    Plan = chosen,
                    Months = months,
                    Identity = id,
                    Problem = $"'{id}' is not a Homebase identity. Type its domain, like frodo.homebase.id.",
                }, StatusCodes.Status400BadRequest);
            }

            var hint = DomainNames.Normalize(host);
            if (!hosts.IsKnown(hint))
            {
                hint = null;
            }

            var nextPath = NextPath(next);
            var signedIn = session.Read(context);
            if (!session.MustSignInFor(next, signedIn) && (requested == null || requested == signedIn.Identity))
            {
                if (nextPath != null)
                {
                    // With a host, from the public page button on their Homebase
                    return Results.Redirect(nextPath == VerifyPages.Root && hint != null ? VerifyPages.Offer : nextPath);
                }
                if (chosen != null)
                {
                    return Results.Redirect(ConfirmUrl(chosen.Id, months));
                }

                // The plans show at once; what the host says comes after (plan-now.js)
                var all = await planStore.ListAsync();
                var view = PlansView.Of(all) with { Identity = signedIn.Identity, PlanNowPending = !WantsPlanNow(context) };
                if (view.PlanNowPending)
                {
                    return Show<ChoosePage>(new { View = view });
                }

                var located = await LocateAsync(context, signedIn with { Host = signedIn.Host ?? hint }, session, plans);
                if (located.Error != null)
                {
                    return located.Error;
                }
                return Show<ChoosePage>(new { View = await view.WithNowAsync(all, located, verifications, subscriptions) });
            }

            if (requested == null)
            {
                // The plans and prices are for anyone; choosing one is not
                return Results.Redirect(chosen != null ? SitePages.SignInFor(chosen.Id, months)
                    : nextPath != null ? SitePages.SignInThen(next!)
                    : SitePages.Pricing);
            }

            // A link from elsewhere signs them in by itself, but must not replace someone else who is signed in: that asks first
            if (signedIn != null && signedIn.Identity != requested && !IsFromThisSite(context))
            {
                return Show<SignInPage>(new
                {
                    Plan = nextPath != null ? null : chosen,
                    Months = months,
                    Next = nextPath != null ? next : null,
                    Identity = requested,
                    Host = hint,
                    SignedInAs = signedIn.Identity,
                });
            }

            // Sent there only if it answers as a Homebase identity, rather than to an error page of someone else's
            if (await ping.ProblemAsync(requested, context.RequestAborted) is { } problem)
            {
                return Show<SignInPage>(new { Plan = chosen, Months = months, Identity = requested, Problem = problem },
                    StatusCodes.Status400BadRequest);
            }

            if (nextPath != null)
            {
                KeepNext(context, next!);
            }
            else if (chosen != null)
            {
                KeepNext(context, NextPlan(chosen.Id, months));
            }
            else
            {
                context.Response.Cookies.Delete(NextPlanCookie, SignInTripCookieOptions());
            }
            var (url, state) = await login.BeginAsync(requested, hint);
            context.Response.Cookies.Append(BegunCookie + state, "1", SignInTripCookieOptions());
            return Results.Redirect(url);
        });

        page.MapGet("/youauth-callback", async (HttpContext context, [FromQuery] string? state,
            [FromQuery(Name = "public_key")] string? publicKey, [FromQuery] string? salt, [FromQuery] string? error,
            [FromQuery(Name = "error_description")] string? errorDescription, UpgradeOptions options,
            UpgradeSession session, YouAuthLogin login, PublicProfiles profiles,
            VerificationService verifications) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            // Only in the browser it was begun in: a link to here must not sign someone in as whoever made it
            if (context.Request.Cookies[BegunCookie + state] == null)
            {
                return Message(StatusCodes.Status400BadRequest, "Not signed in",
                    "This sign-in link has expired or was already used, or was started in another browser. Please start again.");
            }
            context.Response.Cookies.Delete(BegunCookie + state, SignInTripCookieOptions());

            var result = await login.CompleteAsync(state, publicKey, salt, error, errorDescription);
            if (result.Identity == null)
            {
                return Message(StatusCodes.Status400BadRequest, "Not signed in", result.Error!);
            }

            var signedIn = new UpgradeSession.Data(result.Identity, result.HostHint,
                await profiles.NameAsync(result.Identity), result.BegunAt);
            if (session.HasSignedOutSince(signedIn))
            {
                // Not written: it would be refused, and replace whoever is signed in here by now
                return Message(StatusCodes.Status400BadRequest, "Not signed in",
                    "You signed out while this sign-in was on its way. Please start again.");
            }
            session.Write(context, signedIn);
            var next = context.Request.Cookies[NextPlanCookie];
            context.Response.Cookies.Delete(NextPlanCookie, SignInTripCookieOptions());
            var target = NextPath(next) ?? NextPlanUrl(next) ?? Root;

            // Someone not verified, who could have a public page, is told so first; not on the way to something else: a
            // plan, a join link, or the upgrade link on their Homebase (the only one with a host)
            if (target is Root or AccountPages.Root && result.HostHint == null &&
                await verifications.ShouldPromptAsync(result.Identity))
            {
                target = VerifyPages.Offer;
            }
            // From the public page button on their Homebase (the only one with a host), not signing in again mid-check
            else if (target == VerifyPages.Root && result.HostHint != null)
            {
                target = VerifyPages.Offer;
            }
            return Results.Redirect(target);
        });

        // Step 2, confirm
        page.MapGet("/confirm", async (HttpContext context, string? plan, int? months, UpgradeOptions options,
            UpgradeSession session, PlanService plans, PlanStore planStore, PurchaseAccessStore purchaseAccess,
            SubscriptionService subscriptions, VerificationService verifications, MollieOptions mollie) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return SessionEnded();
            }

            var chosen = await ForSaleAsync(planStore, plan);
            if (chosen == null)
            {
                return NotForSale();
            }
            if (chosen.Prices.Count == 0)
            {
                return NoPriceYet(chosen);
            }

            var located = await LocateAsync(context, signedIn, session, plans);
            if (located.Error != null)
            {
                return located.Error;
            }
            if (mollie.Enabled && chosen.IsRegistered)
            {
                return await RegisterAsync(context, verifications, signedIn.Identity, located.Now, chosen, months);
            }
            if (PlanFit.Of(chosen, located.Now) is { CanChoose: false } fit)
            {
                return TooSmall(chosen, fit);
            }
            // With a paid term too, the checkout asks once they choose the $0 one
            if (chosen.CostsNothing &&
                await verifications.MustVerifyForAsync(chosen, chosen.Prices[0], signedIn.Identity, located.Now))
            {
                return await VerifyFirstAsync(context, verifications, signedIn.Identity, located.Now, chosen, months);
            }

            var owned = await subscriptions.OwnedByAsync(signedIn.Identity);
            return Show<ConfirmPage>(new
            {
                Plan = chosen,
                Months = months,
                Now = located.Now,
                CurrentPlanName = await PlanNameAsync(planStore, located.PlanId),
                CanBuy = await purchaseAccess.CanBuyAsync(signedIn.Identity),
                Owned = owned,
                Group = await GroupPlace.OfAsync(subscriptions, signedIn.Identity, owned),
            });
        });

        // Step 3, the checkout of the term chosen: Mollie's card form, or a test checkout while Mollie is off.
        // problem says why the last try did not go through, as one of a few fixed words
        page.MapGet("/checkout", async (HttpContext context, string? plan, int? months, string? problem,
            UpgradeOptions options, UpgradeSession session, PlanStore planStore, IAntiforgery antiforgery,
            PurchaseAccessStore purchaseAccess, SubscriptionService subscriptions, MollieOptions mollie,
            VerificationService verifications, SavedCards savedCards, BillingStore billing, TimeProvider time) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return SessionEnded();
            }
            if (!await purchaseAccess.CanBuyAsync(signedIn.Identity))
            {
                return NotOpenYet();
            }

            var chosen = await ForSaleAsync(planStore, plan);
            if (chosen == null)
            {
                return NotForSale();
            }
            if (mollie.Enabled && chosen.IsRegistered)
            {
                return Results.Redirect(ConfirmUrl(chosen.Id, months));
            }
            var price = TermOf(chosen, months);
            if (price == null)
            {
                return ChooseATerm(chosen);
            }

            // Started first: Mollie may take a while, and the rest is read meanwhile
            var savedCard = mollie.Enabled && price.AmountCents > 0
                ? savedCards.OfAsync(signedIn.Identity)
                : Task.FromResult<SavedCard?>(null);
            // A plan they already pay for: what is left of it is added to this one as extra time
            var owned = await subscriptions.OwnedByAsync(signedIn.Identity);
            var now = time.GetUtcNow().ToUnixTimeMilliseconds();
            var carry = SubscriptionService.CarryOver(owned?.Subscription, price, now);
            return Show<CheckoutPage>(new
            {
                Plan = chosen,
                Price = price,
                Identity = signedIn.Identity,
                CarriedFrom = carry.ExtraMs > 0 ? owned!.PlanName : null,
                // A paid plan: the email receipts go to, asked for first when there is none
                Email = price.AmountCents > 0 ? (await billing.ForAsync(signedIn.Identity)).Email : null,
                Carried = carry.ExtraMs > 0 ? SubscriptionService.Describe(carry.ExtraMs) : null,
                Until = BillingTerm.TermEnd(now, price.Months) + carry.ExtraMs,
                Antiforgery = antiforgery.GetAndStoreTokens(context),
                MollieProfileId = mollie.Enabled && price.AmountCents > 0 ? mollie.ProfileId : null,
                MollieTestMode = mollie.TestMode,
                AlsoVerifies = price.AmountCents > 0 && await verifications.BuyingVerifiesAsync(signedIn.Identity),
                SavedCard = (await savedCard)?.Card,
                Problem = problem switch
                {
                    ProblemDeclined => "Your card was not charged: the payment was declined, or not confirmed with your " +
                                       "bank. Try again, or use another card.",
                    ProblemUnreachable => "We could not reach our payment provider just now. Nothing was charged; " +
                                          "please try again.",
                    ProblemNoSavedCard => "Your saved card can no longer be charged. Nothing was charged; use a card " +
                                          "below.",
                    ProblemEmail => NeedsEmailMessage,
                    ProblemNotEmail => "That is not an email address. " + NeedsEmailMessage,
                    _ => null,
                },
            });
        });

        // Completing the checkout buys the plan for the term: a subscription the owner pays for and is on, its first
        // invoice paid, which sets the plan on their host. With Mollie on, this is only for the owner's saved card
        // (useSaved), charged with no card form; a new card goes through Mollie's card form (/checkout/session), and the
        // plan is bought once it is paid (/paid, the webhook). With Mollie off it is the test checkout, bought at once.
        // Only planId, months and useSaved are read; anything else in the form is ignored
        page.MapPost("/checkout", async (HttpContext context, [FromForm] string? planId, [FromForm] int? months,
            [FromForm] bool? useSaved, [FromForm] string? email, UpgradeOptions options, UpgradeSession session,
            PlanService plans, PlanStore planStore, PurchaseAccessStore purchaseAccess, SubscriptionService subscriptions,
            PaymentService payments, SavedCards savedCards, BillingStore billing, VerificationService verifications,
            TimeProvider time, ILogger<PaymentService> logger) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return SessionEnded();
            }

            // The lock: until purchases open, only testers can change their plan here
            if (!await purchaseAccess.CanBuyAsync(signedIn.Identity))
            {
                return NotOpenYet();
            }

            var plan = await ForSaleAsync(planStore, planId);
            if (plan == null)
            {
                return NotForSale();
            }
            if (payments.Enabled && plan.IsRegistered)
            {
                return Results.Redirect(ConfirmUrl(plan.Id, months));
            }
            var price = TermOf(plan, months);
            if (price == null)
            {
                return ChooseATerm(plan);
            }

            // Not onto a plan for one smaller than what they store (on a group plan they set their own share). A host that
            // cannot say just now does not stop a purchase: the grant waits for it
            var located = await LocateAsync(context, signedIn, session, plans);
            if (!plan.IsGroup && located.Error == null && PlanFit.Of(plan, located.Now) is { CanChoose: false } fit)
            {
                return TooSmall(plan, fit);
            }
            signedIn = located.SignedIn ?? signedIn;
            if (await verifications.MustVerifyForAsync(plan, price, signedIn.Identity, located.Now))
            {
                return await VerifyFirstAsync(context, verifications, signedIn.Identity, located.Now, plan, price.Months);
            }

            // A paid plan needs an email to reach its owner at; the checkout asks for it first
            if (price.AmountCents > 0 &&
                !await billing.HasEmailAsync(signedIn.Identity, email, time.GetUtcNow().ToUnixTimeMilliseconds()))
            {
                return Results.Redirect(CheckoutUrl(plan.Id, price.Months, ProblemEmail));
            }

            if (payments.Enabled && price.AmountCents > 0)
            {
                if (useSaved == true)
                {
                    if (await savedCards.OfAsync(signedIn.Identity) is not { } saved)
                    {
                        return Results.Redirect(CheckoutUrl(plan.Id, price.Months, ProblemNoSavedCard));
                    }
                    try
                    {
                        var paid = await payments.PayWithSavedCardAsync(signedIn.Identity, plan, price, signedIn.Host, saved);
                        return Results.Redirect($"{Root}/paid?payment={paid.Id}");
                    }
                    catch (Exception e) when (MollieException.IsUnreachable(e))
                    {
                        logger.LogWarning("{identity} could not pay for {planId} with their saved card: {error}",
                            signedIn.Identity, plan.Id, e.Message);
                        return Results.Redirect(CheckoutUrl(plan.Id, price.Months, ProblemUnreachable));
                    }
                }
                // A new card is taken by Mollie's card form on the checkout page
                return Results.Redirect(CheckoutUrl(plan.Id, price.Months));
            }

            try
            {
                var bought = await subscriptions.BuyAsync(signedIn.Identity, plan, price, signedIn.Host,
                    price.AmountCents == 0 ? InvoicePaidBy.Free : InvoicePaidBy.TestCheckout, $"test-{Guid.NewGuid():N}");
                return Results.Redirect($"{Root}/done?subscription={bought.Id}");
            }
            catch (SubscriptionRefusedException e)
            {
                return Message(StatusCodes.Status400BadRequest, "Not changed", e.Message, "Manage your plan",
                    AccountPages.Root);
            }
        });

        // The email a paid plan needs, typed on the checkout: saved with the owner's billing details (the rest kept), then
        // back to the checkout, now with the ways to pay
        page.MapPost("/checkout/email", async (HttpContext context, [FromForm] string? planId, [FromForm] int? months,
            [FromForm] string? email, UpgradeOptions options, UpgradeSession session, PlanStore planStore,
            BillingStore billing, TimeProvider time) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return SessionEnded();
            }
            var plan = await ForSaleAsync(planStore, planId);
            var price = plan == null ? null : TermOf(plan, months);
            if (plan == null || price == null)
            {
                return NotForSale();
            }
            return await billing.HasEmailAsync(signedIn.Identity, email, time.GetUtcNow().ToUnixTimeMilliseconds())
                ? Results.Redirect(CheckoutUrl(plan.Id, price.Months))
                : Results.Redirect(CheckoutUrl(plan.Id, price.Months,
                    string.IsNullOrWhiteSpace(email) ? ProblemEmail : ProblemNotEmail));
        });

        // The card form (checkout-embedded.js): a checkout session to open Mollie's card form with, as JSON. The same
        // checks as buying; refused, the page says why
        page.MapPost("/checkout/session", async (HttpContext context, [FromForm] string? planId, [FromForm] int? months,
            [FromForm] string? email, TimeProvider time, UpgradeOptions options, UpgradeSession session, PlanService plans, PlanStore planStore,
            PurchaseAccessStore purchaseAccess, PaymentService payments, BillingStore billing,
            ILogger<PaymentService> logger) =>
        {
            if (!options.Enabled || !payments.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return Refused(StatusCodes.Status401Unauthorized, "Your session has ended. Sign in again to choose a plan.");
            }
            if (!await purchaseAccess.CanBuyAsync(signedIn.Identity))
            {
                return Refused(StatusCodes.Status403Forbidden, "Buying a plan here opens soon.");
            }

            var plan = await ForSaleAsync(planStore, planId);
            var price = plan == null ? null : TermOf(plan, months);
            if (plan == null || price is not { AmountCents: > 0 })
            {
                return Refused(StatusCodes.Status400BadRequest, "That plan is not for sale.");
            }
            if (!await billing.HasEmailAsync(signedIn.Identity, email, time.GetUtcNow().ToUnixTimeMilliseconds()))
            {
                return Refused(StatusCodes.Status400BadRequest, NeedsEmailMessage);
            }

            var located = await LocateAsync(context, signedIn, session, plans);
            if (!plan.IsGroup && located.Error == null && PlanFit.Of(plan, located.Now) is { CanChoose: false } fit)
            {
                return Refused(StatusCodes.Status400BadRequest, $"{plan.Name} has {plan.Storage}. {fit.Note}: choose a plan with more room.");
            }
            signedIn = located.SignedIn ?? signedIn;

            try
            {
                var request = context.Request;
                var token = await payments.StartSessionAsync(signedIn.Identity, plan, price, signedIn.Host,
                    id => $"{request.Scheme}://{request.Host}{Root}/paid?payment={id}");
                return CardSession(context, token);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                logger.LogWarning("{identity} could not start a checkout session for {planId}: {error}", signedIn.Identity,
                    plan.Id, e.Message);
                return Refused(StatusCodes.Status503ServiceUnavailable, "We could not reach our payment provider just now.");
            }
        });

        // Back from confirming a card payment with the bank (Mollie's page): bought once it is paid; a payment declined
        // goes back to the checkout to try again. Only the signed-in identity's own payment
        page.MapGet("/paid", async (HttpContext context, long? payment, UpgradeOptions options,
            UpgradeSession session, PaymentStore paymentStore, PaymentService payments, ILogger<PaymentService> logger) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return SessionEnded();
            }

            var found = payment == null ? null : await paymentStore.GetAsync(payment.Value);
            if (found == null || found.Identity != signedIn.Identity || found.Kind != PaymentKind.Purchase)
            {
                return Message(StatusCodes.Status404NotFound, "Not found", "We could not find that payment.");
            }

            try
            {
                found = await payments.SettleAsync(found);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                // The worker asks again shortly; the page says it is being processed
                logger.LogWarning("Payment {id}: could not ask Mollie how it stands: {error}", found.Id, e.Message);
            }

            if (found.AppliedAt != null)
            {
                return Results.Redirect($"{Root}/done?subscription={found.SubscriptionId}");
            }
            if (found.Status == "paid")
            {
                return Message(StatusCodes.Status409Conflict, "Paid, but not changed",
                    $"We took your payment but could not change your plan: {found.Problem}. We will refund it; " +
                    "contact us if you have questions.", "Manage your plan", AccountPages.Root);
            }
            if (found.IsInFlight)
            {
                return Message(StatusCodes.Status202Accepted, "Payment processing",
                    "Your payment is still being processed. Your plan changes as soon as it goes through, usually " +
                    "within a few minutes.", "Manage your plan", AccountPages.Root);
            }
            return Results.Redirect(CheckoutUrl(found.PlanId, found.TermMonths, ProblemDeclined));
        });

        // Mollie's webhook: id names a payment that changed, and nothing else is believed (it is asked of Mollie).
        // Answered 200 for Ids not ours, so nobody learns which are; an error makes Mollie try again later
        app.MapPost(PaymentService.WebhookPath, async ([FromForm] string? id, [FromQuery] long? check,
            PaymentService payments, VerificationService verifications, ILogger<PaymentService> logger) =>
        {
            if (!payments.Enabled)
            {
                return Results.NotFound();
            }
            if (string.IsNullOrEmpty(id) || !id.StartsWith("tr_", StringComparison.Ordinal) || id.Length > 64)
            {
                return Results.Ok();
            }
            try
            {
                if (check != null)
                {
                    // In the address given to Mollie for a card check
                    await verifications.SettleByIdAsync(check.Value);
                    return Results.Ok();
                }
                await payments.SettleByMollieIdAsync(id);
                await verifications.CheckDisputeAsync(id);
                return Results.Ok();
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                logger.LogWarning("Mollie webhook for {id}: {error}", id, e.Message);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).DisableAntiforgery();

        // Step 4, done: only the signed-in identity's own subscription. The plan is named even if it is no longer for sale
        page.MapGet("/done", async (HttpContext context, long? subscription, UpgradeOptions options,
            UpgradeSession session, PlanGrantStore grants, PlanStore planStore, SubscriptionService subscriptions,
            VerificationService verifications) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return SessionEnded();
            }

            var view = subscription == null ? null : await subscriptions.ViewAsync(subscription.Value);
            if (view == null || view.Subscription.Owner != signedIn.Identity)
            {
                return Message(StatusCodes.Status404NotFound, "Not found", "We could not find that purchase.");
            }

            // Their own plan as set on their host, if they took a seat
            var current = await grants.CurrentForAsync(signedIn.Identity);
            return Show<DonePage>(new
            {
                View = view,
                Plan = await planStore.GetAsync(view.Subscription.PlanId),
                Grant = current?.SubscriptionId == view.Subscription.Id ? current : null,
                Identity = signedIn.Identity,
                Verified = await verifications.ForAsync(signedIn.Identity) is { RevokedAt: null },
            });
        });

        // The form is read only so the antiforgery token is checked
        page.MapPost("/sign-out", async (HttpContext context, IFormCollection form, UpgradeOptions options,
            UpgradeSession session) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }

            // The page may be from before someone else signed in here, in another tab
            var shown = form["identity"].ToString();
            var (kept, other) = await session.SignOutAsync(context, shown);
            if (other != null)
            {
                return Message(StatusCodes.Status409Conflict, "Not signed out",
                    $"You are signed in as {other} now, no longer as {shown}. Sign out from here to end that, or sign in as {shown} first.");
            }

            return kept
                ? Results.Redirect("/")
                : Message(StatusCodes.Status500InternalServerError, "Signed out in this browser only",
                    "You may still be signed in in other browsers. To end that too, sign in and out again in a few minutes.");
        });
    }

    //

    /// <summary>The signed-in owner, found on their host, and what the host says they have now</summary>
    internal record Located(UpgradeSession.Data? SignedIn, IdentityOnHost? Now, IResult? Error)
    {
        public string? PlanId => Now?.PlanId;
    }

    /// <summary>
    /// Sent by plan-now.js when it asks for a page again: the landing pages (/, /upgrade, /account) show first without
    /// what the host says, which can take a while to ask, and answer this with it
    /// </summary>
    public const string PlanNowHeader = "X-Plan-Now";

    // The browser says where a request came from; a link in an email or another app is from nowhere ("none"). One too old
    // to say is let through
    private static bool IsFromThisSite(HttpContext context) =>
        context.Request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin";

    internal static bool WantsPlanNow(HttpContext context) => context.Request.Headers.ContainsKey(PlanNowHeader);

    // Where the identity is and its plan, asked of its host; remembers the host in the session when it moved
    internal static async Task<Located> LocateAsync(HttpContext context, UpgradeSession.Data signedIn,
        UpgradeSession session, PlanService plans)
    {
        var located = await plans.LookUpAsync(signedIn.Identity, signedIn.Host);
        if (located.Host == null)
        {
            return new Located(null, null, Message(StatusCodes.Status404NotFound, "Not found",
                $"We could not find {signedIn.Identity} on our hosts just now. Please try again in a few minutes."));
        }

        if (located.Host != signedIn.Host)
        {
            signedIn = signedIn with { Host = located.Host };
            session.WriteAgain(context, signedIn);
        }

        // Storage add-ons stay whatever plan they choose: plans are compared with the rest of their quota
        var active = (await context.RequestServices.GetRequiredService<AddOnStore>().ListAsync(signedIn.Identity))
            .Where(a => a.IsActive).ToList();
        return new Located(signedIn, located.Identity is { } now
            ? now with
            {
                ExtraBytes = active.Where(a => a.Kind == AddOnKind.Storage).Sum(a => a.Amount),
                MinimumBytes = active.Where(a => a.Kind == AddOnKind.MinimumStorage).Select(a => a.Amount).DefaultIfEmpty().Max(),
            }
            : null, null);
    }

    private const string ProblemDeclined = "declined";
    private const string ProblemUnreachable = "unreachable";
    private const string ProblemNoSavedCard = "no-saved-card";
    private const string ProblemEmail = "email";
    private const string ProblemNotEmail = "not-email";

    private const string NeedsEmailMessage = "Add your email to buy a plan.";

    // Whether the buyer has an email saved, saving the one typed when they had none (the rest of their details kept).
    // One that is not an email is not saved
    internal static string CheckoutUrl(string planId, int months, string? problem = null) =>
        $"{Root}/checkout?plan={Uri.EscapeDataString(planId)}&months={months}" +
        (problem == null ? "" : $"&problem={problem}");

    // The plan, if it is one for sale; null otherwise
    private static async Task<Plan?> ForSaleAsync(PlanStore planStore, string? planId) =>
        await planStore.GetAsync(planId) is { ForSale: true } plan ? plan : null;

    // The plan's name; its Id when it is not a plan here
    private static async Task<string> PlanNameAsync(PlanStore planStore, string? planId) =>
        (await planStore.GetAsync(planId))?.Name ?? planId ?? "none";

    // The term chosen; the plan's only one when none was and it has one
    private static PlanPrice? TermOf(Plan plan, int? months) =>
        months == null ? (plan.Prices.Count == 1 ? plan.Prices[0] : null) : plan.PriceFor(months);

    internal static RazorComponentResult Show<TPage>(object parameters, int status = StatusCodes.Status200OK)
        where TPage : IComponent => new RazorComponentResult<TPage>(parameters) { StatusCode = status };

    internal static RazorComponentResult Show<TPage>(IReadOnlyDictionary<string, object?> parameters,
        int status = StatusCodes.Status200OK)
        where TPage : IComponent => new RazorComponentResult<TPage>(parameters) { StatusCode = status };

    // Registered is not bought: it is what verifying gives, on top of the plan they have. So there is nothing to confirm or
    // pay, nor can it be too small. Verified already, they get what it gives more of now
    private static async Task<IResult> RegisterAsync(HttpContext context, VerificationService verifications, string identity,
        IdentityOnHost? now, Plan registered, int? months)
    {
        if (await verifications.MustVerifyForAsync(registered, registered.Prices[0], identity, now))
        {
            return await VerifyFirstAsync(context, verifications, identity, now, registered, months);
        }
        await verifications.RegisterAsync(identity);
        return Results.Redirect(VerifyPages.Root);
    }

    // A plan, or a term of one, at $0: the card check first, then back to confirming it (VerifyPages). Someone blocked from
    // verifying is told it is the plan they cannot have
    private static async Task<IResult> VerifyFirstAsync(HttpContext context, VerificationService verifications,
        string identity, IdentityOnHost? now, Plan plan, int? months)
    {
        if (await verifications.StateAsync(identity, now) == VerifyState.Blocked)
        {
            return Message(StatusCodes.Status403Forbidden, "Not available",
                $"{plan.Name} needs a card check, which is not open to you. Contact us if you think that is wrong.",
                "Your plan", AccountPages.Root);
        }
        context.Response.Cookies.Append(VerifyForCookie, $"{identity}/{NextPlan(plan.Id, months)}",
            CookieFor(AccountPages.Root, VerificationService.CheckLifetime));
        return Results.Redirect(VerifyPages.Root);
    }

    /// <summary>
    /// Where someone who has verified goes on to: confirming the $0 plan they verified for, once; null when it was not
    /// for a plan, or someone else's on this browser
    /// </summary>
    internal static string? TakeVerifiedFor(HttpContext context, string identity)
    {
        var kept = context.Request.Cookies[VerifyForCookie]?.Split('/') ?? [];
        ForgetVerifyingFor(context);
        return kept.Length == 2 && kept[0] == identity ? NextPlanUrl(kept[1]) : null;
    }

    /// <summary>They no longer verify for a plan: they said "Not now", or came to verify for a page</summary>
    internal static void ForgetVerifyingFor(HttpContext context) =>
        context.Response.Cookies.Delete(VerifyForCookie, CookieFor(AccountPages.Root, VerificationService.CheckLifetime));

    private static void KeepNext(HttpContext context, string next) =>
        context.Response.Cookies.Append(NextPlanCookie, next, SignInTripCookieOptions());

    // For what is kept across the trip to the identity and back
    private static CookieOptions SignInTripCookieOptions() => CookieFor(Root, YouAuthLogin.StateLifetime);

    private static CookieOptions CookieFor(string path, TimeSpan lifetime) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = path,
        MaxAge = lifetime,
    };

    internal static RazorComponentResult Message(int status, string title, string message, string? linkText = null,
        string? linkHref = null) =>
        Show<MessagePage>(new { Title = title, Message = message, LinkText = linkText, LinkHref = linkHref }, status);

    // For checkout-embedded.js, which shows it
    internal static IResult Refused(int status, string error) => Results.Json(new { error }, statusCode: status);

    // For checkout-embedded.js: the token Mollie's card form opens with, for this buyer only, so never kept by a cache
    internal static IResult CardSession(HttpContext context, CardFormSession session)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { clientAccessToken = session.ClientAccessToken, attempt = session.Id });
    }

    private static IResult ChooseATerm(Plan plan) =>
        plan.Prices.Count == 0
            ? NoPriceYet(plan)
            : Message(StatusCodes.Status400BadRequest, "Choose how to pay", $"{plan.Name} is not sold for that term.",
                "Choose how to pay", ConfirmUrl(plan.Id));

    private static IResult NoPriceYet(Plan plan) =>
        Message(StatusCodes.Status400BadRequest, "Not for sale yet", $"{plan.Name} has no price yet.",
            "Choose another plan", Root);

    private static IResult SessionEnded() => Message(StatusCodes.Status401Unauthorized, "Not signed in",
        "Your session has ended. Sign in again to choose a plan.", "Sign in", SitePages.SignIn);

    private static IResult TooSmall(Plan plan, PlanFit fit) => Message(StatusCodes.Status400BadRequest,
        "Too small", $"{plan.Name} has {plan.Storage}. {fit.Note}: choose a plan with more room.", "Choose another plan",
        Root);

    private static IResult NotOpenYet() => Message(StatusCodes.Status403Forbidden, "Coming soon",
        "Buying a plan here opens soon. Until then your plan stays as it is.", "See the plans", Root);

    private static IResult NotForSale() => Message(StatusCodes.Status400BadRequest, "Not for sale",
        "That plan is not for sale.", "Choose another plan", Root);
}

/// <summary>
/// How a plan compares with what the owner has now, as their host says: more room, the same, less, or too little for
/// what they store, which they cannot choose
/// </summary>
/// <param name="Note">"440 GB more than now", "Less than you have now (1 TB)"; null when there is nothing to compare</param>
/// <param name="IsMore">It has more room than they have now</param>
public record PlanFit(string? Note, bool CanChoose, bool IsMore = false)
{
    /// <param name="group">Their place on a group plan, if any: for the one who manages it, another group plan is compared with
    /// the whole of it, not with their own share</param>
    public static PlanFit Of(Plan plan, IdentityOnHost? now, GroupPlace? group = null)
    {
        if (now == null || UpgradePage.SamePlan(plan.Id, now.PlanId))
        {
            return new PlanFit(null, true);
        }
        // A group plan's is for everyone on it, a minimum for one
        var gives = plan.IsGroup ? plan.QuotaBytes : Math.Max(plan.QuotaBytes, now.MinimumBytes);
        if (now.UsedBytes is { } used && used >= gives + now.ExtraBytes)
        {
            return new PlanFit($"You store {StorageSize.Format(used)}", false);
        }
        return (plan.IsGroup && group is { IsManager: true } ? group.View.Subscription.PoolBytes : now.PlanQuotaBytes) switch
        {
            null => new PlanFit(null, true),
            var quota when gives > quota =>
                new PlanFit($"{StorageSize.Format(gives - quota.Value)} more than now", true, IsMore: true),
            var quota when gives == quota => new PlanFit("The same space as now", true),
            var quota => new PlanFit($"Less than you have now ({StorageSize.Format(quota.Value)})", true),
        };
    }
}

/// <summary>
/// The plan whose card is marked recommended. Someone signed in whose host says their quota is recommended the next
/// size up: the smallest plan with more room than they have that they can choose, the first listed when two are the
/// same size; none when no plan has more. Anyone else is recommended the first plan marked so, unless it is theirs.
/// </summary>
public static class PlanRecommendation
{
    private static Plan? For(IEnumerable<Plan> plans, IdentityOnHost? now)
    {
        if (now?.PlanQuotaBytes != null)
        {
            return plans
                .Where(p => PlanFit.Of(p, now) is { CanChoose: true, IsMore: true })
                .OrderBy(p => p.QuotaBytes)
                .FirstOrDefault();
        }
        return plans.FirstOrDefault(p => p.Recommended && !UpgradePage.SamePlan(p.Id, now?.PlanId));
    }

    /// <summary>
    /// One of the plans for one person and one of the group plans, for a page that shows them apart: the next size up only
    /// among those like the owner's own; of the others, the first marked so that they can choose
    /// </summary>
    /// <param name="current">The owner's plan, for sale or not; null when it is not known</param>
    /// <param name="group">Their place on a group plan, if any: on someone else's, more room is a bigger share of it, so none
    /// is recommended</param>
    public static List<Plan> PerGroup(List<Plan> plans, IdentityOnHost? now, Plan? current, GroupPlace? group)
    {
        if (group is { IsGuest: true })
        {
            return [];
        }
        // Someone leaving a group plan has only their own share to replace
        var onGroup = group is { IsManager: true } || current?.IsGroup == true && group is not { IsLeaving: true };
        if (onGroup && now != null)
        {
            // Their host says only their own share of it: the next size up is from all of it
            now = now with { QuotaBytes = (group?.View.Subscription.PoolBytes ?? current!.QuotaBytes) + now.ExtraBytes };
        }
        return new[] { false, true }
            .Select(isGroup => (Plans: plans.Where(p => p.IsGroup == isGroup), IsTheirs: now != null && onGroup == isGroup))
            .Select(group => group.IsTheirs
                ? For(group.Plans, now)
                : For(group.Plans.Where(p => PlanFit.Of(p, now).CanChoose && !UpgradePage.SamePlan(p.Id, now?.PlanId)), null))
            .OfType<Plan>()
            .ToList();
    }
}

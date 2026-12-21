using System.Globalization;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Raven.Hosting.Components;

namespace Raven.Hosting;

/// <summary>
/// The owner's own page (/account), signed in with YouAuth like the upgrade page: their plan now, the subscription they
/// pay for (its term, auto-renew, invoices, and on a group plan its members and their shares), the plan they are on
/// that someone else pays for, and invitations waiting for them. And the join links (/join/&lt;token&gt;) the owner of a
/// group plan sends the people they name: opened signed in as the identity named, they join it. Every change is an
/// antiforgery-checked form post, answered with a redirect back saying what it did or why not. The rules are
/// <see cref="SubscriptionService"/>'s.
/// </summary>
public static class AccountPages
{
    public const string Root = "/account";

    /// <summary>The owner's billing page: their saved card, invoices, and the details on them</summary>
    public const string BillingPath = $"{Root}/billing";

    /// <summary>The join link for an invitation, as the owner sends it</summary>
    public static string JoinUrl(UpgradeOptions options, string token) => $"https://{options.PublicDomain}/join/{token}";

    public static void Map(WebApplication app)
    {
        app.MapGet(Root, async (HttpContext context, string? done, string? error, UpgradeOptions options,
            UpgradeSession session, PlanService plans, PlanStore planStore, SubscriptionService subscriptions,
            VerificationService verifications, SavedCards savedCards, PaymentService payments, BillingStore billing,
            IAntiforgery antiforgery) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextAccount));
            }

            // Their plan as their host says, after the page (plan-now.js); the page shows without it if the host
            // cannot say just now
            var pending = !UpgradePage.WantsPlanNow(context);
            // Asked of Mollie once, with the page; the host's answer after it swaps only the plan parts
            var card = pending ? await savedCards.AskAsync(signedIn.Identity) : (null, false);
            var located = pending ? null : await UpgradePage.LocateAsync(context, signedIn, session, plans);
            var covering = await subscriptions.CoveringAsync(signedIn.Identity);
            var owned = await subscriptions.OwnedByAsync(signedIn.Identity);
            return UpgradePage.Show<AccountPage>(new Dictionary<string, object?>
            {
                ["Identity"] = signedIn.Identity,
                ["PlanNowPending"] = pending,
                ["Now"] = located?.Now,
                ["CurrentPlanName"] = (await planStore.GetAsync(located?.PlanId))?.Name ?? located?.PlanId,
                ["Owned"] = owned,
                ["Covering"] = covering is { } c && c.View.Subscription.Owner != signedIn.Identity ? c.View : null,
                ["Membership"] = covering is { } m && m.View.Subscription.Owner != signedIn.Identity ? m.Member : null,
                ["Invitations"] = await subscriptions.InvitationsForAsync(signedIn.Identity),
                ["OfferVerify"] = located != null &&
                                  await verifications.IsOfferedAsync(signedIn.Identity, located.Now),
                ["Verified"] = located == null
                    ? null
                    : await verifications.VerifiedAsync(signedIn.Identity, located.Now),
                ["SavedCard"] = card.Saved?.Card,
                ["CardKnown"] = card.Answered,
                ["CardPayments"] = payments.Enabled,
                ["RenewalDeclined"] = payments.Enabled && owned?.OpenInvoice is { } open
                    ? await payments.DeclinedForAsync(open.Id) : null,
                ["NeedsEmail"] = NeedsEmail(owned, await billing.ForAsync(signedIn.Identity)),
                ["Options"] = options,
                ["Antiforgery"] = antiforgery.GetAndStoreTokens(context),
                ["Done"] = Notice.Read(context, done),
                ["Error"] = Notice.Read(context, error),
            });
        });

        // Billing: the saved card, every invoice (to open, or pay when due), and the name and address on them
        app.MapGet(BillingPath, async (HttpContext context, string? done, string? error, UpgradeOptions options,
            UpgradeSession session, SubscriptionService subscriptions, PurchaseAccessStore purchaseAccess,
            SavedCards savedCards, PaymentService payments, SubscriptionStore subscriptionStore, BillingStore billing,
            IAntiforgery antiforgery) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextBilling));
            }

            // Mollie is asked alongside the rest
            var card = payments.Enabled
                ? savedCards.AskAsync(signedIn.Identity)
                : Task.FromResult<(SavedCard? Saved, bool Answered)>((null, true));
            var owned = await subscriptions.OwnedByAsync(signedIn.Identity);
            var details = await billing.ForAsync(signedIn.Identity);
            var (saved, answered) = await card;
            return UpgradePage.Show<BillingPage>(new Dictionary<string, object?>
            {
                ["Identity"] = signedIn.Identity,
                ["Owned"] = owned,
                ["CanPay"] = await purchaseAccess.CanBuyAsync(signedIn.Identity),
                ["SavedCard"] = saved?.Card,
                ["CardKnown"] = answered,
                ["CardPayments"] = payments.Enabled,
                ["Invoices"] = await subscriptionStore.InvoicesOfOwnerAsync(signedIn.Identity),
                ["Billing"] = details,
                ["NeedsEmail"] = NeedsEmail(owned, details),
                ["Antiforgery"] = antiforgery.GetAndStoreTokens(context),
                ["Done"] = Notice.Read(context, done),
                ["Error"] = Notice.Read(context, error),
            });
        });

        // The owner names someone on their plan, or takes a seat on it themselves
        app.MapPost($"{Root}/members", (HttpContext context, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                var member = await subscriptions.AddMemberAsync(owned.Subscription.Id, identity, Text(form["identity"]),
                    Gigabytes(form["share"]), Session(context)?.Host);
                return member.Status == MemberStatus.Active
                    ? $"You have a seat on your plan, with {StorageSize.Format(member.QuotaBytes)}."
                    : $"{member.Identity} is invited, with {StorageSize.Format(member.QuotaBytes)}. Send them their link, below.";
            }));

        app.MapPost($"{Root}/members/{{id:long}}/remove", (HttpContext context, long id, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                var removed = await subscriptions.RemoveAsync(owned.Subscription.Id, identity, id);
                return removed.IsLeaving
                    ? $"{removed.Identity} is off your plan. They keep it until {Day(removed.KeepsUntil!.Value)}, then go to the free plan."
                    : $"{removed.Identity}'s invitation is cancelled.";
            }));

        app.MapPost($"{Root}/members/{{id:long}}/link", (HttpContext context, long id, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                var member = await subscriptions.NewLinkAsync(owned.Subscription.Id, identity, id);
                return $"A new link for {member.Identity}; the old one no longer works.";
            }));

        // Shares as typed, in GB, one field per member: share-<member id>
        app.MapPost($"{Root}/shares", (HttpContext context, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                var shares = new Dictionary<long, long>();
                foreach (var key in form.Keys.Where(k => k.StartsWith("share-", StringComparison.Ordinal)))
                {
                    if (long.TryParse(key[6..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                        Gigabytes(form[key]) is { } bytes)
                    {
                        shares[id] = bytes;
                    }
                }
                await subscriptions.SetSharesAsync(owned.Subscription.Id, identity, shares);
                return "Shares saved.";
            }));

        app.MapPost($"{Root}/split", (HttpContext context, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                await subscriptions.SplitEvenlyAsync(owned.Subscription.Id, identity);
                return "Split evenly.";
            }));

        app.MapPost($"{Root}/auto-renew", (HttpContext context, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var owned = await OwnedAsync(subscriptions, identity);
                var on = form["on"] == "true";
                var changed = await subscriptions.SetAutoRenewAsync(owned.Subscription.Id, identity, on);
                return on
                    ? "Auto-renew is on."
                    : $"Auto-renew is off: your plan runs until {Day(changed.PeriodEnd)}, then ends.";
            }));

        // Paying an invoice: charged to the card saved with the first payment when Mollie is on; otherwise it is the
        // test checkout too, so only for those who may buy
        app.MapPost($"{Root}/invoices/{{id:long}}/pay", (HttpContext context, long id, IFormCollection form) =>
            ActAsync(context, BillingPath, async (identity, subscriptions) =>
            {
                var payments = context.RequestServices.GetRequiredService<PaymentService>();
                if (payments.Enabled)
                {
                    return await PayByCardAsync(context.RequestServices, payments, id, identity);
                }
                if (!await context.RequestServices.GetRequiredService<PurchaseAccessStore>().CanBuyAsync(identity))
                {
                    throw new SubscriptionRefusedException("Paying here opens soon. Until then, contact us to pay.");
                }
                var (_, renewed) = await subscriptions.PayAsync(id, "test-checkout", $"test-{Guid.NewGuid():N}", identity);
                return $"Paid: your plan runs until {Day(renewed.PeriodEnd)}.";
            }));

        app.MapPost($"{Root}/leave", (HttpContext context, IFormCollection form) =>
            ActAsync(context, async (identity, subscriptions) =>
            {
                var left = await subscriptions.LeaveAsync(identity);
                return $"You left the plan. You keep it until {Day(left.KeepsUntil!.Value)}, then go to the free plan.";
            }));

        // A new card: saved with a $0 check ("Add a new card"), or paying an open invoice with it. Mollie's card form,
        // which confirms with the bank on the page, then back to /account/card/back
        app.MapGet($"{Root}/card", (HttpContext context, string? problem, IAntiforgery antiforgery) =>
            ShowCardPage(context, antiforgery, problem, null));
        app.MapGet($"{Root}/invoices/{{id:long}}/card", (HttpContext context, long id, string? problem,
                IAntiforgery antiforgery) => ShowCardPage(context, antiforgery, problem, id));

        // The card form's checkout session (checkout-embedded.js), as JSON
        app.MapPost($"{Root}/card/session", (HttpContext context, IFormCollection form) =>
            StartCardSessionAsync(context, null));
        app.MapPost($"{Root}/invoices/{{id:long}}/card/session", (HttpContext context, long id, IFormCollection form) =>
            StartCardSessionAsync(context, id));

        // Back from Mollie's card form: how the payment went, on Billing
        app.MapGet($"{Root}/card/back", async (HttpContext context, long? payment, PaymentStore store,
            PaymentService payments, ILogger<PaymentService> logger) =>
        {
            if (Session(context) is not { } signedIn)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextBilling));
            }
            var found = payment == null ? null : await store.GetAsync(payment.Value);
            if (found == null || found.Identity != signedIn.Identity || found.Kind == PaymentKind.Purchase)
            {
                return ToBilling(error: "We could not find that payment.");
            }
            try
            {
                found = await payments.SettleAsync(found);
            }
            catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning("Payment {id}: could not ask Mollie how it stands: {error}", found.Id, e.Message);
            }
            var isCard = found.Kind == PaymentKind.Card;
            return found switch
            {
                { AppliedAt: not null } => ToBilling(done: isCard ? "Your new card is saved." : "Paid: your plan is renewed, and the card is saved for renewals."),
                { Status: "paid" } => ToBilling(error: $"We took your payment but could not apply it: {found.Problem}. Contact us."),
                { IsInFlight: true } => ToBilling(done: isCard
                    ? "Your card is being checked; it shows here once it goes through."
                    : "Your payment is being processed; the invoice is marked paid once it goes through."),
                _ => Results.Redirect(
                    $"{(isCard ? $"{Root}/card" : $"{Root}/invoices/{found.InvoiceId}/card")}?problem={ProblemDeclined}"),
            };
        });

        // The owner takes their saved card off, at Mollie: it can never be charged again, renewals included
        app.MapPost($"{Root}/card/remove", async (HttpContext context, IFormCollection form, UpgradeOptions options,
            SavedCards savedCards, ILogger<SavedCards> logger) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (Session(context) is not { } signedIn)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextBilling));
            }
            try
            {
                return await savedCards.RemoveAsync(signedIn.Identity)
                    ? ToBilling(done: "Your saved card is removed. Mollie no longer keeps it for us, and it can't be charged.")
                    : ToBilling(error: "There is no saved card to remove.");
            }
            catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning("{identity} could not remove their saved card: {error}", signedIn.Identity, e.Message);
                return ToBilling(error: "We could not reach our payment provider just now. Please try again.");
            }
        });

        // One of the owner's invoices, as a page to print or save as a PDF; ended subscriptions' too
        app.MapGet($"{Root}/invoices/{{id:long}}", async (HttpContext context, long id, UpgradeOptions options,
            UpgradeSession session, SubscriptionStore store, PlanStore plans, BillingStore billing) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (session.Read(context) is not { } signedIn)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextInvoice(id)));
            }
            return await InvoiceViewAsync(store, plans, billing, id, signedIn.Identity) is { } view
                ? UpgradePage.Show<InvoicePage>(new { View = view })
                : UpgradePage.Message(StatusCodes.Status404NotFound, "Not found", "We could not find that invoice.",
                    "Billing", BillingPath);
        });

        // The name, address and email on the owner's invoices. Every field may be left empty, but the email of someone
        // who pays for a plan: one that is not an email, or left out then, is not saved (the rest is)
        app.MapPost(BillingPath, async (HttpContext context, IFormCollection form, UpgradeOptions options,
            BillingStore billing, SubscriptionService subscriptions, TimeProvider time) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            if (Session(context) is not { } signedIn)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextBilling));
            }
            var before = await billing.ForAsync(signedIn.Identity);
            var (details, emailRefused) = BillingDetails.FromForm(signedIn.Identity, form,
                time.GetUtcNow().ToUnixTimeMilliseconds(), before.Email);
            var paid = PaysForAPlan(await subscriptions.OwnedByAsync(signedIn.Identity));
            if (paid && details.Email == null)
            {
                // Left out: the one before is kept
                await billing.SetAsync(details with { Email = before.Email });
                return ToBilling(error: "Your paid plan needs an email. The rest of your details are saved.");
            }
            await billing.SetAsync(details);
            return emailRefused
                ? ToBilling(error: "That is not an email address, so the email was not saved. The rest of your details are.")
                : ToBilling(done: "Your billing details are saved. They are on your invoices from now on.");
        });

        //
        // Join links
        //

        app.MapGet("/join/{token}", async (HttpContext context, string token, UpgradeOptions options,
            UpgradeSession session, SubscriptionService subscriptions, IAntiforgery antiforgery) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return UpgradePage.NextPath(UpgradePage.NextJoin(token)) == null
                    ? NoLongerWorks()
                    : Results.Redirect(SitePages.SignInThen(UpgradePage.NextJoin(token)));
            }

            try
            {
                var (view, member) = await subscriptions.InvitationAsync(token, signedIn.Identity);
                var covering = await subscriptions.CoveringAsync(signedIn.Identity);
                return UpgradePage.Show<JoinPage>(new Dictionary<string, object?>
                {
                    ["View"] = view,
                    ["Member"] = member,
                    ["Plan"] = await context.RequestServices.GetRequiredService<PlanStore>().GetAsync(view.Subscription.PlanId),
                    ["Covering"] = covering?.View,
                    ["Token"] = token,
                    ["Antiforgery"] = antiforgery.GetAndStoreTokens(context),
                });
            }
            catch (SubscriptionRefusedException e)
            {
                return UpgradePage.Message(StatusCodes.Status400BadRequest, "Cannot join", e.Message, "Your plan", Root);
            }
        });

        app.MapPost("/join/{token}", async (HttpContext context, string token, IFormCollection form,
            UpgradeOptions options, UpgradeSession session, SubscriptionService subscriptions) =>
        {
            if (!options.Enabled)
            {
                return Results.NotFound();
            }
            var signedIn = session.Read(context);
            if (signedIn == null)
            {
                return Results.Redirect(SitePages.SignInThen(UpgradePage.NextJoin(token)));
            }

            try
            {
                if (form["action"] == "decline")
                {
                    await subscriptions.DeclineAsync(token, signedIn.Identity);
                    return Back(done: "Invitation declined.");
                }
                var (view, member) = await subscriptions.JoinAsync(token, signedIn.Identity, signedIn.Host);
                return Back(done: $"You joined {view.Subscription.Owner}'s {view.PlanName}, with {StorageSize.Format(member.QuotaBytes)}.");
            }
            catch (SubscriptionRefusedException e)
            {
                return UpgradePage.Message(StatusCodes.Status400BadRequest, "Cannot join", e.Message, "Your plan", Root);
            }
        });
    }

    //

    // Signed in, does the change, and goes back to /account saying what it did or why not
    private static Task<IResult> ActAsync(HttpContext context, Func<string, SubscriptionService, Task<string>> change) =>
        ActAsync(context, Root, change);

    // As above, back to the page given: /account, or Billing
    private static async Task<IResult> ActAsync(HttpContext context, string back,
        Func<string, SubscriptionService, Task<string>> change)
    {
        if (!context.RequestServices.GetRequiredService<UpgradeOptions>().Enabled)
        {
            return Results.NotFound();
        }
        var signedIn = Session(context);
        if (signedIn == null)
        {
            return Results.Redirect(SitePages.SignInThen(back == BillingPath ? UpgradePage.NextBilling : UpgradePage.NextAccount));
        }
        try
        {
            return new Notice(back, await change(signedIn.Identity,
                context.RequestServices.GetRequiredService<SubscriptionService>()));
        }
        catch (InvalidInvitationCodeRequestException e)
        {
            return new Notice(back, error: e.Message);
        }
    }

    // An open invoice of the owner's, charged to their saved card; refused when they have none, or one is under way
    private static async Task<string> PayByCardAsync(IServiceProvider services, PaymentService payments, long invoiceId,
        string owner)
    {
        var store = services.GetRequiredService<SubscriptionStore>();
        var invoice = await store.GetInvoiceAsync(invoiceId);
        var subscription = invoice == null ? null : await store.GetAsync(invoice.SubscriptionId);
        if (invoice is not { Status: InvoiceStatus.Open } || subscription is not { IsActive: true } ||
            subscription.Owner != owner)
        {
            throw new SubscriptionRefusedException("That invoice is not open.");
        }

        CardPayment? payment;
        try
        {
            payment = await payments.ChargeInvoiceAsync(invoice, subscription);
        }
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
        {
            throw new SubscriptionRefusedException("We could not reach our payment provider just now. Please try again.");
        }
        return payment switch
        {
            null => throw new SubscriptionRefusedException(
                "There is no saved card to charge, or a payment for this invoice is already under way. Contact us to pay."),
            { AppliedAt: not null } => "Paid: your plan is renewed.",
            { Status: "paid" } => $"We took your payment but could not apply it: {payment.Problem}. Contact us.",
            { IsInFlight: true } => "Your payment is being processed; the invoice is marked paid once it goes through.",
            _ => "Your saved card was not charged: the payment was declined. Pay with a new card instead.",
        };
    }

    private const string ProblemDeclined = "declined";

    // The card form for a new card: to save it, or to pay the owner's open invoice with it
    private static async Task<IResult> ShowCardPage(HttpContext context, IAntiforgery antiforgery, string? problem,
        long? invoiceId)
    {
        var services = context.RequestServices;
        if (!services.GetRequiredService<UpgradeOptions>().Enabled)
        {
            return Results.NotFound();
        }
        if (Session(context) is not { } signedIn)
        {
            return Results.Redirect(SitePages.SignInThen(UpgradePage.NextBilling));
        }
        if (!services.GetRequiredService<PaymentService>().Enabled)
        {
            return ToBilling(error: "Cards are not taken here yet.");
        }

        Invoice? invoice = null;
        if (invoiceId != null && (invoice = await OpenInvoiceOfAsync(services, invoiceId.Value, signedIn.Identity)) == null)
        {
            return ToBilling(error: "That invoice is not open.");
        }
        var planName = invoice == null ? null
            : (await services.GetRequiredService<PlanStore>().GetAsync(invoice.PlanId))?.Name ?? invoice.PlanId;
        return UpgradePage.Show<AccountCardPage>(new
        {
            Title = invoice == null ? "Add a new card" : "Pay with a new card",
            Amount = invoice == null ? "$0.00" : invoice.Price.Amount,
            What = invoice == null
                ? "We only check that the card works: nothing is charged. If you have a saved card, this one replaces it."
                : $"Your {planName} plan, {Day(invoice.PeriodStart)} to {Day(invoice.PeriodEnd)}.",
            SessionUrl = invoice == null ? $"{Root}/card/session" : $"{Root}/invoices/{invoice.Id}/card/session",
            Mollie = services.GetRequiredService<MollieOptions>(),
            Problem = problem switch
            {
                ProblemDeclined => "That did not work: the card was declined, or not confirmed with your bank. Try again, " +
                                   "or use another card.",
                _ => null,
            },
            Antiforgery = antiforgery.GetAndStoreTokens(context),
        });
    }

    // The card form's checkout session, as JSON: a $0 payment that saves the card, or the invoice paid with it. Refused,
    // the page says why
    private static async Task<IResult> StartCardSessionAsync(HttpContext context, long? invoiceId)
    {
        var services = context.RequestServices;
        var payments = services.GetRequiredService<PaymentService>();
        if (!services.GetRequiredService<UpgradeOptions>().Enabled || !payments.Enabled)
        {
            return Results.NotFound();
        }
        if (Session(context) is not { } signedIn)
        {
            return UpgradePage.Refused(StatusCodes.Status401Unauthorized, "Your session has ended. Sign in again.");
        }
        if (await payments.TooManyNewCardsAsync(signedIn.Identity))
        {
            return UpgradePage.Refused(StatusCodes.Status429TooManyRequests, "That is as many cards as can be tried in a " +
                                                                              "day. Nothing was charged; please try again tomorrow, or contact us.");
        }

        var request = context.Request;
        string ReturnUrl(long id) => $"{request.Scheme}://{request.Host}{Root}/card/back?payment={id}";
        try
        {
            var token = invoiceId == null
                ? await payments.StartSavingCardSessionAsync(signedIn.Identity, ReturnUrl)
                : await payments.StartPayingInvoiceSessionAsync(signedIn.Identity, invoiceId.Value, ReturnUrl);
            if (token == null)
            {
                return UpgradePage.Refused(StatusCodes.Status409Conflict,
                    "That invoice is not open, or a payment for it is already under way.");
            }
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { clientAccessToken = token });
        }
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
        {
            services.GetRequiredService<ILogger<PaymentService>>().LogWarning(
                "{identity} could not start a card session: {error}", signedIn.Identity, e.Message);
            return UpgradePage.Refused(StatusCodes.Status503ServiceUnavailable,
                "We could not reach our payment provider just now. Nothing was charged; please try again.");
        }
    }

    // The owner's own invoice, while it is open on a running subscription; null otherwise
    private static async Task<Invoice?> OpenInvoiceOfAsync(IServiceProvider services, long invoiceId, string owner)
    {
        var store = services.GetRequiredService<SubscriptionStore>();
        var invoice = await store.GetInvoiceAsync(invoiceId);
        var subscription = invoice == null ? null : await store.GetAsync(invoice.SubscriptionId);
        return invoice is { Status: InvoiceStatus.Open } && subscription is { IsActive: true } && subscription.Owner == owner
            ? invoice
            : null;
    }

    /// <summary>
    /// An invoice of a subscription the identity pays (or paid) for, as its page shows it; null when there is no such
    /// invoice, or it was voided
    /// </summary>
    internal static async Task<InvoiceView?> InvoiceViewAsync(SubscriptionStore store, PlanStore plans, BillingStore billing,
        long id, string owner)
    {
        if (await store.GetInvoiceAsync(id) is not { } invoice || invoice.Status == InvoiceStatus.Void ||
            await store.GetAsync(invoice.SubscriptionId) is not { } subscription || subscription.Owner != owner)
        {
            return null;
        }
        return new InvoiceView(invoice, InvoiceView.NumberOf(invoice.Id),
            (await plans.GetAsync(invoice.PlanId))?.Name ?? invoice.PlanId, subscription.Seats,
            await billing.ForAsync(owner));
    }

    private static UpgradeSession.Data? Session(HttpContext context) =>
        context.RequestServices.GetRequiredService<UpgradeSession>().Read(context);

    private static async Task<SubscriptionView> OwnedAsync(SubscriptionService subscriptions, string identity) =>
        await subscriptions.OwnedByAsync(identity) ??
        throw new SubscriptionRefusedException("You do not pay for a plan.");

    private static IResult Back(string? done = null, string? error = null) => new Notice(Root, done, error);

    private static IResult ToBilling(string? done = null, string? error = null) => new Notice(BillingPath, done, error);

    // Whether they pay for a plan that is running: such an owner must have an email we can reach them at
    internal static bool PaysForAPlan(SubscriptionView? owned) => owned?.Subscription is { IsActive: true, PriceCents: > 0 };

    // An owner of a running paid plan with no email saved: told to add one (renewals are not held up for it)
    private static bool NeedsEmail(SubscriptionView? owned, BillingDetails details) => PaysForAPlan(owned) && details.Email == null;

    private static IResult NoLongerWorks() => UpgradePage.Message(StatusCodes.Status404NotFound, "Cannot join",
        "This link does not work. Ask whoever sent it for a new one.");

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // GB as typed (50, 12.5) in bytes, 1024-based like the plans; null when nothing was typed
    private static long? Gigabytes(string? value)
    {
        var text = Text(value);
        if (text == null)
        {
            return null;
        }
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gb) || gb <= 0)
        {
            throw new SubscriptionRefusedException($"'{text}' is not a number of GB, like 50 or 12.5");
        }
        return (long)decimal.Round(gb * (1L << 30));
    }

    private static string Day(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToString("d MMMM yyyy");
}

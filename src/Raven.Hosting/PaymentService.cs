namespace Raven.Hosting;

/// <summary>
/// Card payments by Mollie (README, "Payments"), on top of the subscriptions tracked here:
/// <list type="bullet">
/// <item>Buying, saving a card, or paying an invoice with a new card: Mollie's card form on a checkout session, for a
/// first payment, which saves the card on the buyer's Mollie customer. The card and the bank's confirmation are in
/// Mollie's frames on our page; Mollie makes the payments, so they are found by the Id here in their metadata
/// (<see cref="StartSessionAsync"/>). Paid, it buys the plan (<see cref="SubscriptionService.BuyAsync"/>).</item>
/// <item>Renewing: once an invoice is due, the saved card is charged, up to <see cref="MostTries"/> times a day apart
/// (an admin's "Charge saved card now" is not one of them).
/// Paid, it pays the invoice (<see cref="SubscriptionService.PayAsync"/>). Never paid, the subscription runs out
/// through its grace as before.</item>
/// <item>Whoever hears first that a payment is paid applies it, once: the payer's return, Mollie's webhook, or the
/// worker, which asks after payments still open each minute (so it works with no webhook, as in development).</item>
/// </list>
/// A payment paid that cannot be applied (the plan was changed meanwhile so its members no longer fit) is logged as an
/// error and kept with its problem: it must be refunded in Mollie's dashboard.
/// </summary>
public class PaymentService(
    MollieOptions options,
    MollieClient mollie,
    PaymentStore store,
    SubscriptionStore subscriptionStore,
    SubscriptionService subscriptions,
    PlanStore planStore,
    VerificationService verifications,
    SavedCards savedCards,
    ChatNews news,
    UpgradeOptions site,
    TimeProvider time,
    ILogger<PaymentService> logger)
{
    public const string PaidBy = "mollie";
    public const string WebhookPath = "/payments/mollie-webhook";

    /// <summary>How many times a due invoice is charged to the saved card before it is left to run out</summary>
    public const int MostTries = 3;

    /// <summary>
    /// Tries with a new card an owner may make on Your plan in a day, as many as verifying allows: more would make it a
    /// way to test stolen cards
    /// </summary>
    public const int NewCardsPerDay = 10;

    /// <summary>Whether the owner has used up their tries with a new card for today</summary>
    public async Task<bool> TooManyNewCardsAsync(string identity) =>
        await store.NewCardTriesSinceAsync(identity, Now - (long)TimeSpan.FromDays(1).TotalMilliseconds) >= NewCardsPerDay;

    private static readonly TimeSpan BetweenTries = TimeSpan.FromDays(1);

    // One payment applied at a time, so a return and a webhook at once cannot both buy the plan
    private readonly SemaphoreSlim _lock = new(1, 1);

    // One charge on a saved card started at a time, so two clicks at once cannot both charge it
    private readonly SemaphoreSlim _savedCardLock = new(1, 1);
    // One refund at a time: two clicks never give the money back twice
    private readonly SemaphoreSlim _refundLock = new(1, 1);

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    public bool Enabled => options.Enabled;

    // Mollie must reach it, so only on the public site; without it the worker asks after payments instead
    private string? WebhookUrl => site.UrlOf(WebhookPath);

    /// <summary>
    /// Pays for a plan with the owner's saved card: no card form, and no bank page (should their bank want one, the
    /// charge is declined, and they pay with the card form instead). Returns the payment as it is now, usually settled;
    /// a second click within a few minutes returns the first one's payment rather than charging again.
    /// </summary>
    public async Task<CardPayment> PayWithSavedCardAsync(string identity, Plan plan, PlanPrice price, string? host,
        SavedCard card)
    {
        await _savedCardLock.WaitAsync();
        CardPayment payment;
        try
        {
            if (await store.RecentCardPurchaseAsync(identity, plan.Id, price, Now - (long)TimeSpan.FromMinutes(5).TotalMilliseconds)
                is { } recent)
            {
                return recent;
            }
            payment = await store.AddAsync(PaymentKind.Purchase, identity, plan.Id, price, null, host, Now, card.CustomerId,
                savedCard: true);
        }
        finally
        {
            _savedCardLock.Release();
        }

        try
        {
            var made = await mollie.CreateRecurringPaymentAsync(card.CustomerId, price.AmountCents,
                $"Raven Hosting {plan.Name}, {price.Text}", WebhookUrl, new { payment = payment.Id, identity },
                card.Card.MandateId);
            // One declined at once is still open here, so settling it keeps and logs why
            await store.SetMollieIdAsync(payment.Id, made.Id, made is { IsFinal: true, IsPaid: false } ? "open" : made.Status);
            logger.LogInformation("Payment {id} ({mollieId}) started: {identity} buying {planId} for {price} with their saved card",
                payment.Id, made.Id, identity, plan.Id, price.Text);
            return await SettleAsync(made, (await store.GetAsync(payment.Id))!);
        }
        catch (Exception e) when (MollieException.IsUnreachable(e))
        {
            await store.SetStatusAsync(payment.Id, "error", e.Message);
            throw;
        }
    }

    /// <summary>
    /// Starts paying for a plan with Mollie's new card form: a checkout session, whose token opens the form in the
    /// buyer's browser. Loading the checkout again goes on with the session there is, so two tabs do not pay twice.
    /// </summary>
    /// <param name="returnUrl">Where Mollie sends them once paid, given the payment's Id here</param>
    public Task<CardFormSession> StartSessionAsync(string identity, Plan plan, PlanPrice price, string? host,
        Func<long, string> returnUrl) =>
        SessionAsync(PaymentKind.Purchase, identity, plan.Id, price, null, host,
            $"Raven Hosting {plan.Name}, {price.Text}", returnUrl);

    /// <summary>
    /// Saves a new card for the owner (Your plan, "Add a new card"): a checkout session for a $0 first payment on their own
    /// customer. Once it works the card is their saved card, and the one before it is taken off.
    /// </summary>
    /// <param name="returnUrl">Where Mollie sends them back to, given the payment's Id here</param>
    public Task<CardFormSession> StartSavingCardSessionAsync(string identity, Func<long, string> returnUrl) =>
        SessionAsync(PaymentKind.Card, identity, "", new PlanPrice(0, 0), null, null,
            "Raven Hosting card check, nothing is charged", returnUrl);

    /// <summary>
    /// Pays an open invoice with a new card: a checkout session for a first payment, so the card is saved for the renewals
    /// after it. Null when the invoice is not the owner's to pay, or a payment for it is under way.
    /// </summary>
    /// <param name="returnUrl">Where Mollie sends them back to, given the payment's Id here</param>
    public async Task<CardFormSession?> StartPayingInvoiceSessionAsync(string identity, long invoiceId, Func<long, string> returnUrl)
    {
        if (await subscriptionStore.OpenInvoiceOfOwnerAsync(invoiceId, identity) is not ({ } invoice, _))
        {
            return null;
        }

        // Earlier sessions for it are asked after first, as the card may have gone through on one; one still unused is
        // not a payment under way, and is gone on with if it is open
        foreach (var payment in await store.ForInvoiceAsync(invoice.Id))
        {
            var now = payment is { SessionId: not null, Status: "new" } ? await SettleAsync(payment) : payment;
            if (now.Status == "paid" || now.IsInFlight && !(now.SessionId != null && now.Status == "new"))
            {
                return null;
            }
        }
        var planName = (await planStore.GetAsync(invoice.PlanId))?.Name ?? invoice.PlanId;
        return await SessionAsync(PaymentKind.Invoice, identity, invoice.PlanId, invoice.Price, invoice.Id, null,
            $"Raven Hosting {planName}, {invoice.Price.Text}, invoice {invoice.Id}", returnUrl);
    }

    // A checkout session for a first payment on the owner's customer, which saves the card: a purchase, an invoice, or only
    // the card ($0). Loading the page again goes on with the open session there is, so two tabs do not pay twice
    private async Task<CardFormSession> SessionAsync(string kind, string identity, string planId, PlanPrice price, long? invoiceId,
        string? host, string description, Func<long, string> returnUrl)
    {
        // Only one made today on the customer they pay as now: a payment on another is not theirs any more (it saves the
        // card where renewals do not look)
        var customerId = await CustomerAsync(identity);
        if (await store.UnusedSessionAsync(kind, identity, planId, price, invoiceId, customerId,
                Now - (long)TimeSpan.FromDays(1).TotalMilliseconds) is { } unused)
        {
            var existing = await mollie.GetSessionAsync(unused.SessionId!);
            if (existing.Status == "open")
            {
                logger.LogInformation("Payment {id} (checkout session {session}) gone on with by {identity}", unused.Id, existing.Id, identity);
                return new CardFormSession(unused.Id, existing.ClientAccessToken);
            }
        }

        var payment = await store.AddAsync(kind, identity, planId, price, invoiceId, host, Now, customerId);
        try
        {
            var session = await mollie.CreateSessionAsync(customerId, price.AmountCents, description, returnUrl(payment.Id),
                WebhookUrl, new { payment = payment.Id, invoice = invoiceId, identity });
            await store.SetSessionIdAsync(payment.Id, session.Id);
            logger.LogInformation("Payment {id} (checkout session {session}) started: {identity}, {kind} {planId} for {price}",
                payment.Id, session.Id, identity, kind, planId, price.Text);
            return new CardFormSession(payment.Id, session.ClientAccessToken);
        }
        catch (Exception e) when (MollieException.IsUnreachable(e))
        {
            await store.SetStatusAsync(payment.Id, "error", e.Message);
            throw;
        }
    }

    /// <summary>
    /// Whether the renewal charge to the saved card for an open invoice was declined, for Your plan: what to say, or
    /// null when the latest charge was not declined, none was made yet, or Mollie could not be asked (that is tried
    /// again, and is not theirs to fix). The owner's own tries with a new card are not renewal charges.
    /// </summary>
    public async Task<string?> DeclinedForAsync(long invoiceId) =>
        (await store.ForInvoiceAsync(invoiceId)).LastOrDefault(p => p.SavedCard) is { Status: "failed" }
            ? "the card was declined"
            : null;

    /// <summary>
    /// Charges one of the owner's open invoices to their saved card now (Your plan's "Pay", or an admin), without the
    /// worker's limits on tries. Refused when it is not an open invoice of a running subscription they pay for; null as
    /// <see cref="ChargeInvoiceAsync"/>.
    /// </summary>
    /// <param name="madeBy">An admin who asked for it (admin:&lt;identity&gt;), so the worker does not count it as one of
    /// its tries; null for the owner</param>
    public async Task<CardPayment?> ChargeOpenInvoiceAsync(long invoiceId, string owner, string? madeBy = null)
    {
        var (invoice, subscription) = await subscriptionStore.OpenInvoiceOfOwnerAsync(invoiceId, owner) ??
                                      throw new SubscriptionRefusedException("That invoice is not open.");
        return await ChargeInvoiceAsync(invoice, subscription, madeBy);
    }

    /// <summary>
    /// Charges an open invoice to the card saved with the owner's first payment. Null when they have no saved card,
    /// or a charge for it is already under way or paid.
    /// </summary>
    public async Task<CardPayment?> ChargeInvoiceAsync(Invoice invoice, Subscription subscription, string? madeBy = null)
    {
        var customerId = await store.CustomerOfAsync(subscription.Owner);
        if (customerId == null || invoice.Status != InvoiceStatus.Open)
        {
            return null;
        }
        if ((await store.ForInvoiceAsync(invoice.Id)).Any(p => p.IsInFlight || p.Status == "paid"))
        {
            return null;
        }

        var payment = await store.AddAsync(PaymentKind.Invoice, subscription.Owner, invoice.PlanId, invoice.Price,
            invoice.Id, null, Now, customerId, savedCard: true, madeBy: madeBy);
        try
        {
            var planName = (await planStore.GetAsync(invoice.PlanId))?.Name ?? invoice.PlanId;
            // The newest card, by name: should an older one still be on the customer, Mollie would pick either
            var saved = (await savedCards.AskAsync(subscription.Owner)).Saved;
            var made = await mollie.CreateRecurringPaymentAsync(customerId, invoice.AmountCents,
                $"Raven Hosting {planName}, {invoice.Price.Text}, invoice {invoice.Id}", WebhookUrl,
                new { payment = payment.Id, invoice = invoice.Id, identity = subscription.Owner },
                saved?.CustomerId == customerId ? saved.Card.MandateId : null);
            // One declined at once is still open here, so settling it keeps and logs why
            await store.SetMollieIdAsync(payment.Id, made.Id, made is { IsFinal: true, IsPaid: false } ? "open" : made.Status);
            logger.LogInformation("Payment {id} ({mollieId}) started: invoice {invoice} charged to {owner}'s saved card",
                payment.Id, made.Id, invoice.Id, subscription.Owner);
            return await SettleAsync(made, (await store.GetAsync(payment.Id))!);
        }
        catch (Exception e) when (MollieException.IsUnreachable(e))
        {
            // No saved card that works (no mandate), or Mollie unreachable: counted as a try
            await store.SetStatusAsync(payment.Id, "error", e.Message);
            logger.LogWarning("Payment {id}: could not charge invoice {invoice} to {owner}'s saved card: {error}",
                payment.Id, invoice.Id, subscription.Owner, e.Message);
            return await store.GetAsync(payment.Id);
        }
    }

    /// <summary>Asks Mollie how a payment stands and applies it if paid. Returns it as it is now.</summary>
    public async Task<CardPayment> SettleAsync(CardPayment payment)
    {
        if (payment.SessionId != null)
        {
            return await SettleSessionAsync(payment);
        }
        if (payment.MollieId == null || payment.AppliedAt != null || !payment.IsInFlight && payment.Status != "paid")
        {
            return payment;
        }
        return await SettleAsync(await mollie.GetPaymentAsync(payment.MollieId), payment);
    }

    /// <summary>Mollie's webhook: it says only which payment changed; what it is now is asked of Mollie</summary>
    public async Task SettleByMollieIdAsync(string mollieId)
    {
        if (await store.ByMollieIdAsync(mollieId) is { SessionId: null } payment)
        {
            await SettleAsync(payment);
            return;
        }

        // Otherwise it may be one Mollie made for a checkout session. Anyone can post an Id here: one Mollie does not
        // know is none of ours
        MolliePayment remote;
        try
        {
            remote = await mollie.GetPaymentAsync(mollieId);
        }
        catch (MollieException e) when (e.NotFound)
        {
            return;
        }
        if (remote.OurId is { } id && await store.GetAsync(id) is { SessionId: not null } purchase &&
            await IsForAsync(remote, purchase))
        {
            await SettleAsync(remote, purchase);
        }
    }

    /// <summary>
    /// Gives a paid payment's money back in full, from the admin pages: one of ours paid, or one an alert is about. The plan
    /// it paid for is left as it is. Refused when there is nothing to refund, or it was refunded already.
    /// </summary>
    public async Task<CardRefund> RefundAsync(string mollieId, string by)
    {
        await _refundLock.WaitAsync();
        try
        {
            return await RefundLockedAsync(mollieId, by);
        }
        finally
        {
            _refundLock.Release();
        }
    }

    private async Task<CardRefund> RefundLockedAsync(string mollieId, string by)
    {
        var noted = await store.RefundForAsync(mollieId);
        if (noted is { IsPending: false })
        {
            throw new SubscriptionRefusedException("That payment was refunded already.");
        }
        if (noted != null)
        {
            // Asked of Mollie before, with no answer heard: Mollie says whether it made it
            if ((await mollie.RefundsOfAsync(mollieId)).FirstOrDefault() is { } made)
            {
                logger.LogWarning("Payment {mollieId}: a refund asked before was made ({refundId}); noted now", mollieId, made);
                return await store.CompleteRefundAsync(mollieId, made, Now, by);
            }
            return await AskRefundAsync(noted, by);
        }

        var (identity, amount) = await store.ByMollieIdAsync(mollieId) is { Status: "paid" } payment
            ? (payment.Identity, payment.AmountCents)
            : await store.AlertForAsync(mollieId) is { } alert
                ? (alert.Identity, alert.AmountCents)
                : throw new SubscriptionRefusedException("That is not a paid payment of ours.");
        if (amount <= 0)
        {
            throw new SubscriptionRefusedException("Nothing was charged, so there is nothing to refund.");
        }

        // Noted first: should the answer be lost, the next try asks Mollie rather than refunding again
        var pending = await store.AddPendingRefundAsync(mollieId, identity, amount, by, Now) ??
                      throw new SubscriptionRefusedException("That payment was refunded already.");
        return await AskRefundAsync(pending, by);
    }

    // Asks Mollie for a refund noted as pending. Refused by Mollie, it is forgotten so it can be asked again; not
    // answered, it stays pending
    private async Task<CardRefund> AskRefundAsync(CardRefund pending, string by)
    {
        string refundId;
        try
        {
            refundId = await mollie.RefundAsync(pending.MolliePaymentId, pending.AmountCents,
                $"Raven Hosting refund for {pending.Identity}");
        }
        catch (MollieException)
        {
            await store.DropPendingRefundAsync(pending.MolliePaymentId);
            throw;
        }
        // Said before it is written, so it is never lost
        logger.LogWarning("Payment {mollieId}: {price} refunded to {identity} by {by} ({refundId})", pending.MolliePaymentId,
            Money.Format(pending.AmountCents), pending.Identity, by, refundId);
        return await store.CompleteRefundAsync(pending.MolliePaymentId, refundId, Now, by);
    }

    /// <summary>The worker, every round: asks after payments still open, whose webhook may not come</summary>
    public async Task SettleOpenAsync()
    {
        if (!Enabled)
        {
            return;
        }

        var before = Now - (long)TimeSpan.FromMinutes(2).TotalMilliseconds;
        // Most checkout sessions are only looked at: asked after every round while new, then now and then for a day;
        // after that, only the webhook could say otherwise
        var sessionsAfter = Now - (long)TimeSpan.FromDays(1).TotalMilliseconds;
        var watchedAfter = Now - (long)SessionWatchedFor.TotalMilliseconds;
        var sessions = (await store.OpenSessionsAsync(sessionsAfter, before))
            .Where(p => (p.SubmittedAt ?? p.CreatedAt) > watchedAfter || DueForAnotherLook(p.Id));
        foreach (var payment in (await store.InFlightAsync(before)).Concat(sessions))
        {
            try
            {
                await SettleAsync(payment);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                logger.LogWarning("Payment {id}: could not ask Mollie how it stands: {error}", payment.Id, e.Message);
            }
        }
    }

    // How long a new checkout session is asked after every round, and how often after that until its day is over
    private static readonly TimeSpan SessionWatchedFor = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SessionAskedEvery = TimeSpan.FromMinutes(30);
    private readonly Dictionary<long, long> _sessionAskedAt = [];

    // An older session's turn to be asked again; kept in memory, so after a restart each is asked once more at once
    private bool DueForAnotherLook(long paymentId)
    {
        lock (_sessionAskedAt)
        {
            if (_sessionAskedAt.TryGetValue(paymentId, out var at) && at > Now - (long)SessionAskedEvery.TotalMilliseconds)
            {
                return false;
            }
            _sessionAskedAt[paymentId] = Now;
            if (_sessionAskedAt.Count > 10_000)
            {
                _sessionAskedAt.Clear();
            }
            return true;
        }
    }

    /// <summary>The worker, hourly: charges invoices that are due to the owners' saved cards</summary>
    public async Task ChargeDueAsync()
    {
        if (!Enabled)
        {
            return;
        }

        foreach (var invoice in (await subscriptionStore.OpenInvoicesAsync()).Values.Where(i => i.DueAt <= Now))
        {
            var subscription = await subscriptionStore.GetAsync(invoice.SubscriptionId);
            if (subscription is not { IsActive: true, AutoRenew: true })
            {
                continue;
            }
            // The worker's own charges to the saved card (and the owner's "Pay"); tries with a new card, and charges an
            // admin asked for, are not counted
            var tries = (await store.ForInvoiceAsync(invoice.Id)).Where(p => p.SavedCard && p.MadeBy == null).ToList();
            if (tries.Count >= MostTries ||
                tries.Count > 0 && tries[^1].CreatedAt > Now - (long)BetweenTries.TotalMilliseconds)
            {
                continue;
            }
            await ChargeInvoiceAsync(invoice, subscription);
        }
    }

    //

    // A purchase on a checkout session: the paid one of the payments Mollie made for it, or the latest
    private async Task<CardPayment> SettleSessionAsync(CardPayment payment)
    {
        if (payment.AppliedAt != null || payment.Status is "error" or CardPayment.Refunded)
        {
            return payment;
        }

        // The session first: one that has expired makes no more payments, so the list after it is complete
        var session = await mollie.GetSessionAsync(payment.SessionId!);
        if (await CustomerOfAsync(payment, session) is not { } customerId)
        {
            return payment;
        }
        var made = new List<MolliePayment>();
        var madeAny = false;
        foreach (var remote in await mollie.PaymentsOfAsync(customerId))
        {
            madeAny |= remote.OurId == payment.Id;
            if (remote.OurId == payment.Id && await IsForAsync(remote, payment, session))
            {
                made.Add(remote);
            }
        }

        // Each card tried, not only the one it stands with
        foreach (var failed in made.Where(p => p is { IsFinal: true, IsPaid: false }))
        {
            LogStatus(payment, failed);
        }
        if ((made.FirstOrDefault(p => p.IsPaid) ?? made.FirstOrDefault(p => !p.IsFinal) ?? made.FirstOrDefault()) is { } current)
        {
            payment = await SettleAsync(current, payment);
        }
        if (!madeAny && payment.SubmittedAt <= Now - (long)StuckAfter.TotalMilliseconds && await store.SetStuckAsync(payment.Id, Now))
        {
            var what = payment.Kind switch
            {
                PaymentKind.Purchase => $"{(await planStore.GetAsync(payment.PlanId))?.Name ?? payment.PlanId}, {payment.Price.Text}",
                PaymentKind.Invoice => $"Invoice {payment.InvoiceId}, {payment.Price.Text}",
                _ => "Saving a card, $0",
            };
            logger.LogError("Payment {id} (checkout session {session}, {sessionStatus}, customer {customer}) got nowhere: {identity} sent " +
                            "the card form for {what}, but Mollie made no payment", payment.Id, session.Id, session.Status, customerId,
                payment.Identity, what);
            await news.PaymentStuckAsync(payment.Identity, what);
        }
        if (session.Status == "expired" && payment.AppliedAt == null && made.All(p => p.IsFinal && !p.IsPaid))
        {
            await store.SetStatusAsync(payment.Id, "expired", payment.Problem);
            payment = (await store.GetAsync(payment.Id))!;
        }
        return payment;
    }

    /// <summary>How long after the card form is sent Mollie should have made a payment</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(2);

    private readonly OnceEach _logged = new();

    // Why a card did not work is said nowhere else afterwards
    private void LogStatus(CardPayment payment, MolliePayment remote)
    {
        if (remote.IsFinal && !remote.IsPaid)
        {
            if (!_logged.IsFirst(remote.Id))
            {
                return;
            }
            logger.LogWarning("Payment {id} ({mollieId}, checkout session {session}) of {price} by {identity} is {status}: {why}", payment.Id,
                remote.Id, payment.SessionId ?? "none", Money.Format(payment.AmountCents), payment.Identity, remote.Status, remote.Why);
            return;
        }
        logger.LogInformation("Payment {id} ({mollieId}) is {status}", payment.Id, remote.Id, remote.Status);
    }

    // Whether Mollie's payment is for this purchase: by the customer it was made on, for its price
    private async Task<bool> IsForAsync(MolliePayment remote, CardPayment purchase, MollieSession? session = null)
    {
        if (remote.CustomerId == await CustomerOfAsync(purchase, session) && remote.AmountCents == purchase.AmountCents)
        {
            return true;
        }
        logger.LogError("Mollie payment {mollieId} says it is for payment {id}, but its buyer or amount is not that one's",
            remote.Id, purchase.Id);
        return false;
    }

    private async Task<CardPayment> SettleAsync(MolliePayment remote, CardPayment payment)
    {
        if (payment.Kind == PaymentKind.Card)
        {
            return await SettleCardAsync(remote, payment);
        }
        var appliedBefore = payment.AppliedAt != null;
        payment = await ApplyAsync(remote, payment);
        // Outside the lock: it waits on Mollie and the buyer's host
        if (payment is { Kind: PaymentKind.Purchase, AppliedAt: not null } && payment.MollieId == remote.Id)
        {
            await verifications.BoughtAsync(payment.Identity, remote);
        }
        // A new card it was paid with is the saved card now (a saved card's own charge changes nothing)
        if (!payment.SavedCard && !appliedBefore && payment.AppliedAt != null && payment.MollieId == remote.Id)
        {
            await savedCards.KeepNewestAsync(payment.Identity,
                payment.Kind == PaymentKind.Purchase ? SavedCards.HowPurchase : SavedCards.HowInvoice);
        }
        return payment;
    }

    private async Task<CardPayment> ApplyAsync(MolliePayment remote, CardPayment payment)
    {
        await _lock.WaitAsync();
        try
        {
            payment = (await store.GetAsync(payment.Id))!;
            var isNewTry = payment.MollieId != remote.Id;
            if (payment.Status == CardPayment.Refunded)
            {
                // Its money was given back, by an admin: it is never applied
                return payment;
            }
            if (payment.SessionId != null && payment.MollieId != remote.Id)
            {
                // Another try on the same session; one that did not work never replaces the one that did
                if (payment.AppliedAt != null || payment.Status == "paid")
                {
                    if (remote.IsPaid)
                    {
                        logger.LogError("Payment {id} of {price} by {identity} was paid twice: refund {mollieId} in Mollie",
                            payment.Id, Money.Format(payment.AmountCents), payment.Identity, remote.Id);
                        await store.AddAlertAsync(payment.Id, remote.Id, remote.AmountCents ?? payment.AmountCents,
                            "Paid twice: a second payment on the same checkout", Now);
                    }
                    return payment;
                }
                await store.SetMollieIdAsync(payment.Id, remote.Id, payment.Status);
            }
            if (payment.AppliedAt != null)
            {
                return payment;
            }
            if (remote.Status != payment.Status || isNewTry)
            {
                await store.SetStatusAsync(payment.Id, remote.Status, remote.IsPaid ? null : remote.FailureReason);
                LogStatus(payment, remote);
            }
            if (!remote.IsPaid)
            {
                return (await store.GetAsync(payment.Id))!;
            }

            try
            {
                long? subscriptionId;
                if (payment.Kind == PaymentKind.Purchase)
                {
                    var plan = await planStore.GetAsync(payment.PlanId) ??
                               throw new SubscriptionRefusedException($"There is no plan '{payment.PlanId}' any more.");
                    subscriptionId = (await subscriptions.BuyAsync(payment.Identity, plan, payment.Price, payment.Host,
                        PaidBy, remote.Id)).Id;
                }
                else
                {
                    subscriptionId = (await subscriptions.PayAsync(payment.InvoiceId!.Value, PaidBy, remote.Id)).Subscription.Id;
                }
                await store.MarkAppliedAsync(payment.Id, subscriptionId, Now);
            }
            catch (SubscriptionRefusedException e)
            {
                await store.SetStatusAsync(payment.Id, "paid", $"Paid, but not applied: {e.Message}");
                await store.AddAlertAsync(payment.Id, remote.Id, payment.AmountCents, $"Paid, but not applied: {e.Message}",
                    Now);
                logger.LogError("Payment {id} ({mollieId}) of {price} by {identity} was paid but could not be applied, " +
                                "so it must be refunded in Mollie: {problem}", payment.Id, remote.Id,
                    Money.Format(payment.AmountCents), payment.Identity, e.Message);
            }
            return (await store.GetAsync(payment.Id))!;
        }
        finally
        {
            _lock.Release();
        }
    }

    // Saving a card: nothing to apply. Done once the card works (a $0 payment may only be authorized)
    private async Task<CardPayment> SettleCardAsync(MolliePayment remote, CardPayment payment)
    {
        // On a checkout session: the try it is now, unless one has already saved the card
        if (payment.AppliedAt != null)
        {
            return payment;
        }
        var isNewTry = payment.MollieId != remote.Id;
        if (payment.SessionId != null && isNewTry)
        {
            await store.SetMollieIdAsync(payment.Id, remote.Id, payment.Status);
        }
        if (remote.Status != payment.Status || isNewTry)
        {
            await store.SetStatusAsync(payment.Id, remote.Status, remote.IsPaid ? null : remote.FailureReason);
            LogStatus(payment, remote);
        }
        if (payment.AppliedAt == null && remote.Status is "paid" or "authorized")
        {
            await store.MarkAppliedAsync(payment.Id, null, Now);
            await savedCards.KeepNewestAsync(payment.Identity, SavedCards.HowAccount);
            logger.LogInformation("Payment {id} ({mollieId}): {identity} saved a new card", payment.Id, remote.Id,
                payment.Identity);
        }
        return (await store.GetAsync(payment.Id))!;
    }

    // The customer a payment was made on. The owner's may have changed since, by saving a card when verifying, so for a
    // payment older than the customer kept with it, its session says
    private async Task<string?> CustomerOfAsync(CardPayment payment, MollieSession? session = null) =>
        payment.CustomerId ??
        (payment.SessionId == null ? null : (session ?? await mollie.GetSessionAsync(payment.SessionId)).CustomerId) ??
        await store.CustomerOfAsync(payment.Identity);

    // The identity's Mollie customer, made the first time they pay
    private async Task<string> CustomerAsync(string identity)
    {
        if (await store.CustomerOfAsync(identity) is { } existing)
        {
            return existing;
        }
        var created = await mollie.CreateCustomerAsync(identity);
        await store.SetCustomerAsync(identity, created, Now);
        return created;
    }
}

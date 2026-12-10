namespace Raven.Hosting;

/// <summary>
/// Card payments by Mollie (README, "Payments"), on top of the subscriptions tracked here:
/// <list type="bullet">
/// <item>Buying: the checkout's card fields are Mollie's and give a card token; with it a first payment is made, which
/// saves the card on the buyer's Mollie customer. The buyer confirms it with their bank on Mollie's page and comes back
/// to <c>/upgrade/paid</c>. Paid, it buys the plan (<see cref="SubscriptionService.BuyAsync"/>).</item>
/// <item>Renewing: once an invoice is due, the saved card is charged, up to <see cref="MostTries"/> times a day apart.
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
    UpgradeOptions site,
    TimeProvider time,
    ILogger<PaymentService> logger)
{
    public const string PaidBy = "mollie";
    public const string WebhookPath = "/payments/mollie-webhook";

    /// <summary>How many times a due invoice is charged to the saved card before it is left to run out</summary>
    public const int MostTries = 3;

    private static readonly TimeSpan BetweenTries = TimeSpan.FromDays(1);

    // One payment applied at a time, so a return and a webhook at once cannot both buy the plan
    private readonly SemaphoreSlim _lock = new(1, 1);

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    public bool Enabled => options.Enabled;

    // Mollie must reach it, so only on the public site; without it the worker asks after payments instead
    private string? WebhookUrl => site.PublicDomain == "" ? null : $"https://{site.PublicDomain}{WebhookPath}";

    /// <summary>
    /// Starts paying for a plan with the token from the card fields. Returns the payment and where the buyer goes to
    /// confirm it with their bank; with no such page, they go straight to <paramref name="returnUrl"/>'s page.
    /// </summary>
    /// <param name="returnUrl">Where they come back to, given the payment's Id here</param>
    public async Task<(CardPayment Payment, string? CheckoutUrl)> StartPurchaseAsync(string identity, Plan plan,
        PlanPrice price, string? host, string cardToken, Func<long, string> returnUrl)
    {
        var customerId = await CustomerAsync(identity);
        var payment = await store.AddAsync(PaymentKind.Purchase, identity, plan.Id, price, null, host, Now);
        try
        {
            var made = await mollie.CreateFirstPaymentAsync(customerId, price.AmountCents,
                $"Raven Hosting {plan.Name}, {price.Text}", cardToken, returnUrl(payment.Id),
                WebhookUrl, new { payment = payment.Id, identity });
            await store.SetMollieIdAsync(payment.Id, made.Id, made.Status);
            logger.LogInformation("Payment {id} ({mollieId}) started: {identity} buying {planId} for {price}", payment.Id,
                made.Id, identity, plan.Id, price.Text);
            return ((await store.GetAsync(payment.Id))!, made.CheckoutUrl);
        }
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
        {
            await store.SetStatusAsync(payment.Id, "error", e.Message);
            throw;
        }
    }

    /// <summary>
    /// Charges an open invoice to the card saved with the owner's first payment. Null when they have no saved card,
    /// or a charge for it is already under way or paid.
    /// </summary>
    public async Task<CardPayment?> ChargeInvoiceAsync(Invoice invoice, Subscription subscription)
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
            invoice.Id, null, Now);
        try
        {
            var planName = (await planStore.GetAsync(invoice.PlanId))?.Name ?? invoice.PlanId;
            var made = await mollie.CreateRecurringPaymentAsync(customerId, invoice.AmountCents,
                $"Raven Hosting {planName}, {invoice.Price.Text}, invoice {invoice.Id}", WebhookUrl,
                new { payment = payment.Id, invoice = invoice.Id, identity = subscription.Owner });
            await store.SetMollieIdAsync(payment.Id, made.Id, made.Status);
            logger.LogInformation("Payment {id} ({mollieId}) started: invoice {invoice} charged to {owner}'s saved card",
                payment.Id, made.Id, invoice.Id, subscription.Owner);
            return await SettleAsync(made, (await store.GetAsync(payment.Id))!);
        }
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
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
        if (payment.MollieId == null || payment.AppliedAt != null || !payment.IsInFlight && payment.Status != "paid")
        {
            return payment;
        }
        return await SettleAsync(await mollie.GetPaymentAsync(payment.MollieId), payment);
    }

    /// <summary>Mollie's webhook: it says only which payment changed; what it is now is asked of Mollie</summary>
    public async Task SettleByMollieIdAsync(string mollieId)
    {
        if (await store.ByMollieIdAsync(mollieId) is { } payment)
        {
            await SettleAsync(payment);
        }
    }

    /// <summary>The worker, every round: asks after payments still open, whose webhook may not come</summary>
    public async Task SettleOpenAsync()
    {
        if (!Enabled)
        {
            return;
        }

        foreach (var payment in await store.InFlightAsync(Now - (long)TimeSpan.FromMinutes(2).TotalMilliseconds))
        {
            try
            {
                await SettleAsync(payment);
            }
            catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
            {
                logger.LogWarning("Payment {id}: could not ask Mollie how it stands: {error}", payment.Id, e.Message);
            }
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
            var tries = await store.ForInvoiceAsync(invoice.Id);
            if (tries.Count >= MostTries ||
                tries.Count > 0 && tries[^1].CreatedAt > Now - (long)BetweenTries.TotalMilliseconds)
            {
                continue;
            }
            await ChargeInvoiceAsync(invoice, subscription);
        }
    }

    //

    private async Task<CardPayment> SettleAsync(MolliePayment remote, CardPayment payment)
    {
        await _lock.WaitAsync();
        try
        {
            payment = (await store.GetAsync(payment.Id))!;
            if (payment.AppliedAt != null)
            {
                return payment;
            }
            if (remote.Status != payment.Status)
            {
                await store.SetStatusAsync(payment.Id, remote.Status, remote.IsPaid ? null : remote.FailureReason);
                logger.LogInformation("Payment {id} ({mollieId}) is {status}", payment.Id, remote.Id, remote.Status);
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

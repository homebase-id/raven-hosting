namespace Raven.Hosting;

/// <summary>The owner's saved card, on their Mollie customer</summary>
public record SavedCard(string CustomerId, MollieCard Card);

/// <summary>An owner's saved card, for an admin</summary>
/// <param name="Card">Null when they have none, or Mollie did not answer</param>
/// <param name="Answered">Whether Mollie said, in time</param>
/// <param name="How">How it was saved (<see cref="SavedCards.HowText"/>); null when not known</param>
/// <param name="CustomerId">Their Mollie customer, if they have one</param>
/// <param name="DashboardUrl">That customer in Mollie's dashboard, as Mollie gives it; null when it did not say</param>
public record SavedCardLookup(MollieCard? Card, bool Answered, string? How, string? CustomerId, string? DashboardUrl);

/// <summary>
/// The card an owner keeps on file (README, "Saved cards"). Mollie keeps the card; here there is only the owner's Mollie
/// customer (PaymentStore), which renewals charge too, and a note of the card as last heard (<see cref="SavedCardRecord"/>)
/// for the admin lists. A card is saved by ticking "Save this card for later" when verifying, by paying with a new card
/// (a plan or an invoice), or by adding one on Your plan; only the newest is kept. The checkout offers it ("Pay $5 with
/// Visa ending 4242"), Your plan shows it, to replace or remove, and so does the identity's admin page.
/// </summary>
public class SavedCards(
    MollieOptions options,
    MollieClient mollie,
    PaymentStore store,
    VerificationStore verifications,
    TimeProvider time,
    ILogger<SavedCards> logger)
{
    public const string HowVerifying = "verifying";
    public const string HowPurchase = "purchase";
    public const string HowInvoice = "invoice";
    public const string HowAccount = "account";

    /// <summary>How a card was saved, as an admin reads it: "when verifying"</summary>
    public static string HowText(string? how) => how switch
    {
        HowVerifying => "when verifying",
        HowPurchase => "with a purchase",
        HowInvoice => "paying an invoice",
        HowAccount => "on Your plan",
        _ => "",
    };

    /// <summary>What saving a card means, wherever a card is saved: Mollie keeps it, not us</summary>
    public const string Kept = "Your card is saved for later payments and renewals. It is stored by Mollie, our payment " +
                               "provider, which is certified to PCI DSS Level 1, the highest security standard for card " +
                               "payments. We never see or keep your card number, only a reference to it. You can remove " +
                               "it any time from Your plan.";

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>How long a page waits for Mollie to say what card an owner has saved, before going on without it</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The owner's newest saved card that can still be charged; null when none, or Mollie cannot say within
    /// <see cref="Patience"/>
    /// </summary>
    public async Task<SavedCard?> OfAsync(string identity) => (await AskAsync(identity)).Saved;

    /// <summary>
    /// The owner's saved card, as <see cref="OfAsync"/>, and whether Mollie said: a page that tells them they have none
    /// must not when Mollie did not answer
    /// </summary>
    public async Task<(SavedCard? Saved, bool Answered)> AskAsync(string identity)
    {
        try
        {
            return (await FindAsync(identity).WaitAsync(Patience), true);
        }
        catch (Exception e) when (e is TimeoutException or MollieException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Could not ask Mollie for {identity}'s saved card: {error}", identity, e.Message);
            return (null, false);
        }
    }

    /// <summary>The owner's saved card for their admin page; Mollie is not waited for longer than the time given</summary>
    public async Task<SavedCardLookup> LookUpAsync(string identity, TimeSpan patience)
    {
        var customer = await store.CustomerOfAsync(identity);
        var dashboard = DashboardAsync(customer, patience);
        try
        {
            var saved = await FindAsync(identity).WaitAsync(patience);
            return new SavedCardLookup(saved?.Card, true, (await store.SavedCardOfAsync(identity))?.How, customer,
                await dashboard);
        }
        catch (Exception e) when (e is TimeoutException or MollieException or HttpRequestException or TaskCanceledException)
        {
            return new SavedCardLookup(null, false, null, customer, await dashboard);
        }
    }

    // The customer's dashboard link, asked alongside the cards; null when Mollie does not say in time
    private async Task<string?> DashboardAsync(string? customer, TimeSpan patience)
    {
        if (!options.Enabled || customer == null)
        {
            return null;
        }
        try
        {
            return await mollie.CustomerDashboardAsync(customer).WaitAsync(patience);
        }
        catch (Exception e) when (e is TimeoutException or MollieException or HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// A card check's customer becomes the owner's, and its card their saved card, for buying and renewals. The cards on
    /// the customer they had before are taken off, so only the newest is kept.
    /// </summary>
    public async Task AdoptAsync(string identity, string customerId)
    {
        var before = await store.CustomerOfAsync(identity);
        await store.SetCustomerAsync(identity, customerId, Now);
        try
        {
            if (before != null && before != customerId)
            {
                await RevokeAllAsync(identity, before);
            }
        }
        finally
        {
            await KeepNewestAsync(identity, HowVerifying);
        }
    }

    /// <summary>
    /// A new card was saved on the owner's customer (paying with it, or adding it): it is their saved card now, and the
    /// ones before it are taken off. Never throws: the payment it came with has gone through already.
    /// </summary>
    public async Task KeepNewestAsync(string identity, string how)
    {
        try
        {
            if (!options.Enabled || await store.CustomerOfAsync(identity) is not { } customer)
            {
                return;
            }
            var cards = await mollie.CardsOfAsync(customer);
            foreach (var older in cards.Skip(1))
            {
                await mollie.RevokeCardAsync(customer, older.MandateId);
            }
            var before = await store.SavedCardOfAsync(identity);
            var newest = cards.FirstOrDefault();
            await NoteAsync(identity, customer, newest,
                newest != null && before?.MandateId == newest.MandateId ? before.How : how);
        }
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Could not tidy {identity}'s saved cards after a new one: {error}", identity, e.Message);
        }
    }

    /// <summary>Takes every card off the owner's customer, so none can be charged; false when they had none</summary>
    public async Task<bool> RemoveAsync(string identity)
    {
        if (await store.CustomerOfAsync(identity) is not { } customer)
        {
            return false;
        }
        var removed = await RevokeAllAsync(identity, customer);
        await NoteAsync(identity, customer, null, null);
        return removed;
    }

    // Mollie unreachable throws. What Mollie says is noted, for the admin lists
    private async Task<SavedCard?> FindAsync(string identity)
    {
        if (!options.Enabled || await store.CustomerOfAsync(identity) is not { } customer)
        {
            return null;
        }
        MollieCard? card;
        try
        {
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var cards = await mollie.CardsOfAsync(customer);
            card = cards.FirstOrDefault(c => c.Expires == null || c.Expires >= today);
            // Only the newest is kept. A card paid with may only be chargeable at Mollie a little after the payment, when
            // the one before it was not yet taken off
            foreach (var older in cards.Where(c => c.MandateId != (card ?? cards[0]).MandateId))
            {
                try
                {
                    await mollie.RevokeCardAsync(customer, older.MandateId);
                    logger.LogInformation("{identity}'s older saved card {mandateId} was taken off", identity, older.MandateId);
                }
                catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
                {
                    // Asked again the next time the card is looked up
                    logger.LogWarning("Could not take {identity}'s older saved card off: {error}", identity, e.Message);
                }
            }
        }
        catch (MollieException e) when (e.NotFound)
        {
            // A customer made with the other key, test or live
            return null;
        }
        var before = await store.SavedCardOfAsync(identity);
        if (before?.MandateId != card?.MandateId || before?.TestMode != options.TestMode)
        {
            // Saved before this was noted (when verifying, as the card checks say, or else with a purchase), or taken
            // off at Mollie
            var how = card == null ? null
                : before?.How ?? (await verifications.IsKeptCustomerAsync(customer) ? HowVerifying : HowPurchase);
            await NoteAsync(identity, customer, card, how);
        }
        return card == null ? null : new SavedCard(customer, card);
    }

    private Task NoteAsync(string identity, string customer, MollieCard? card, string? how) =>
        store.SetSavedCardAsync(new SavedCardRecord(identity, customer, card?.MandateId, card?.Label, card?.LastDigits,
            card?.Expires, how, options.TestMode, Now, card == null ? Now : null));

    private async Task<bool> RevokeAllAsync(string identity, string customer)
    {
        try
        {
            var cards = await mollie.CardsOfAsync(customer);
            foreach (var card in cards)
            {
                await mollie.RevokeCardAsync(customer, card.MandateId);
            }
            if (cards.Count > 0)
            {
                logger.LogInformation("{identity}'s saved cards on {customer} were taken off ({count})", identity, customer,
                    cards.Count);
            }
            return cards.Count > 0;
        }
        catch (MollieException e) when (e.NotFound)
        {
            return false;
        }
    }
}

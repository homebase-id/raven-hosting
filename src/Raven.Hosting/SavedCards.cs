namespace Raven.Hosting;

/// <summary>The owner's saved card, on their Mollie customer</summary>
public record SavedCard(string CustomerId, MollieCard Card);

/// <summary>An owner's saved card, for an admin</summary>
/// <param name="Card">Null when they have none, or Mollie did not answer</param>
/// <param name="Answered">Whether Mollie said, in time</param>
/// <param name="WhenVerifying">Saved by ticking the box when verifying, rather than with a purchase</param>
public record SavedCardLookup(MollieCard? Card, bool Answered, bool WhenVerifying);

/// <summary>
/// The card an owner keeps on file (README, "Saved cards"). Mollie keeps the card; here there is only the owner's Mollie
/// customer (PaymentStore), which renewals charge too. A card is saved by ticking "Save this card for later" when
/// verifying, or by buying a plan with a new card. The checkout offers it ("Use Visa ending 4242"), Your plan shows it,
/// to remove, and so does the identity's admin page.
/// </summary>
public class SavedCards(
    MollieOptions options,
    MollieClient mollie,
    PaymentStore store,
    VerificationStore verifications,
    TimeProvider time,
    ILogger<SavedCards> logger)
{
    /// <summary>How long a page waits for Mollie to say what card an owner has saved, before going on without it</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The owner's newest saved card that can still be charged; null when none, or Mollie cannot say within
    /// <see cref="Patience"/>
    /// </summary>
    public async Task<SavedCard?> OfAsync(string identity)
    {
        try
        {
            return await FindAsync(identity).WaitAsync(Patience);
        }
        catch (Exception e) when (e is TimeoutException or MollieException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Could not ask Mollie for {identity}'s saved card: {error}", identity, e.Message);
            return null;
        }
    }

    /// <summary>The owner's saved card for their admin page; Mollie is not waited for longer than the time given</summary>
    public async Task<SavedCardLookup> LookUpAsync(string identity, TimeSpan patience)
    {
        try
        {
            return await FindAsync(identity).WaitAsync(patience) is { } saved
                ? new SavedCardLookup(saved.Card, true, await verifications.IsKeptCustomerAsync(saved.CustomerId))
                : new SavedCardLookup(null, true, false);
        }
        catch (Exception e) when (e is TimeoutException or MollieException or HttpRequestException or TaskCanceledException)
        {
            return new SavedCardLookup(null, false, false);
        }
    }

    /// <summary>
    /// A card check's customer becomes the owner's, and its card their saved card, for buying and renewals. The cards on
    /// the customer they had before are taken off, so only the newest is kept.
    /// </summary>
    public async Task AdoptAsync(string identity, string customerId)
    {
        var before = await store.CustomerOfAsync(identity);
        await store.SetCustomerAsync(identity, customerId, time.GetUtcNow().ToUnixTimeMilliseconds());
        if (before != null && before != customerId)
        {
            await RevokeAllAsync(identity, before);
        }
    }

    /// <summary>Takes every card off the owner's customer, so none can be charged; false when they had none</summary>
    public async Task<bool> RemoveAsync(string identity) =>
        await store.CustomerOfAsync(identity) is { } customer && await RevokeAllAsync(identity, customer);

    // Mollie unreachable throws
    private async Task<SavedCard?> FindAsync(string identity)
    {
        if (!options.Enabled || await store.CustomerOfAsync(identity) is not { } customer)
        {
            return null;
        }
        try
        {
            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            return (await mollie.CardsOfAsync(customer)).FirstOrDefault(c => c.Expires == null || c.Expires >= today) is
                { } card
                ? new SavedCard(customer, card)
                : null;
        }
        catch (MollieException e) when (e.NotFound)
        {
            // A customer made with the other key, test or live
            return null;
        }
    }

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

namespace Raven.Hosting;

/// <summary>The owner's saved card, on their Mollie customer</summary>
public record SavedCard(string CustomerId, MollieCard Card);

/// <summary>
/// The card an owner keeps on file (README, "Saved cards"). Mollie keeps the card; here there is only the owner's Mollie
/// customer (PaymentStore), which renewals charge too. A card is saved by ticking "Save this card for later" when
/// verifying, or by buying a plan with a new card. The checkout offers it ("Use Visa ending 4242"), and Your plan shows
/// it, to remove.
/// </summary>
public class SavedCards(
    MollieOptions options,
    MollieClient mollie,
    PaymentStore store,
    TimeProvider time,
    ILogger<SavedCards> logger)
{
    /// <summary>The owner's newest saved card that can still be charged; null when none, or Mollie cannot say just now</summary>
    public async Task<SavedCard?> OfAsync(string identity)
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
        catch (Exception e) when (e is MollieException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Could not ask Mollie for {identity}'s saved card: {error}", identity, e.Message);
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
        await store.SetCustomerAsync(identity, customerId, time.GetUtcNow().ToUnixTimeMilliseconds());
        if (before != null && before != customerId)
        {
            await RevokeAllAsync(identity, before);
        }
    }

    /// <summary>Takes every card off the owner's customer, so none can be charged; false when they had none</summary>
    public async Task<bool> RemoveAsync(string identity) =>
        await store.CustomerOfAsync(identity) is { } customer && await RevokeAllAsync(identity, customer);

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

namespace Raven.Hosting;

/// <summary>Whether an owner can get a public page by verifying with a card, or why not</summary>
public enum VerifyState
{
    /// <summary>Not here: Mollie is off, or only testers may and they are not one</summary>
    Closed,
    Verified,

    /// <summary>An admin revoked their verification, or turned their public page off</summary>
    Blocked,

    /// <summary>They have a public page already, from their plan, and verifying would add nothing</summary>
    HasPage,

    /// <summary>They have a public page, but only as long as they share someone else's group plan: nobody checked a card of
    /// theirs, so they can verify, and must before a plan at $0</summary>
    SharedPage,

    /// <summary>Their host has not said whether they have a public page</summary>
    Unknown,
    Offered,

    /// <summary>They have a public page of their own, and verifying would add email, storage or aliases</summary>
    OfferedMore,
}

/// <summary>What someone verified is shown: that they are, and how the public page it gave them stands</summary>
/// <param name="PageOn">Whether they have a public page, as their host says; null when it does not say</param>
/// <param name="CanTurnOn">Whether the page is off though it should be on: changed on the host, or not yet set there</param>
public record VerifiedStatus(string Identity, bool? PageOn, bool CanTurnOn);

/// <summary>What the owner's latest card check came to</summary>
public enum CardCheckOutcome
{
    Verified,

    /// <summary>The bank has yet to answer</summary>
    Waiting,
    Declined,
    CardUsed,
}

/// <summary>A card check not begun: the identity has tried too often today</summary>
public class TooManyTriesException : Exception;

/// <summary>
/// Verifying owners by a card (README, "Verified identities"): a working card is enough to trust an identity with a
/// public page and email, as a way to keep spammers out. It is shown by a $0 card payment, which charges nothing, or by
/// buying a plan. What it gives are add-ons, which stay whatever plan the identity is on.
/// </summary>
public class VerificationService(
    MollieOptions options,
    MollieClient mollie,
    VerificationStore store,
    AddOnStore addOns,
    PlanService plans,
    PlanStore planStore,
    PlanGrantStore grants,
    PurchaseAccessStore access,
    SubscriptionStore subscriptions,
    SubscriptionService subscriptionService,
    SavedCards savedCards,
    UpgradeOptions site,
    ChatNews news,
    TimeProvider time,
    ILogger<VerificationService> logger)
{
    /// <summary>How many identities one card can verify with $0 checks</summary>
    public const int IdentitiesPerCard = 3;

    /// <summary>Who gave the add-ons of verifying, on the identity's admin page</summary>
    public const string AddedBy = "verification";

    // Stops trying out stolen cards here
    private const int TriesPerDay = 10;

    private static readonly TimeSpan DismissedFor = TimeSpan.FromDays(30);

    // A check is gone on with for an hour, and given up on after two
    private static readonly TimeSpan CheckReusedFor = TimeSpan.FromHours(1);
    public static readonly TimeSpan CheckLifetime = TimeSpan.FromHours(2);

    // How long the worker asks after a new check each round
    private static readonly TimeSpan CheckWatchedFor = TimeSpan.FromMinutes(15);

    // After signing in, the host is not waited for longer than this to say whether to show the offer
    private static readonly TimeSpan PromptPatience = TimeSpan.FromSeconds(4);

    // One verification at a time, so the return and the webhook at once cannot both give the page, nor two identities
    // slip past the limit on one card
    private readonly SemaphoreSlim _lock = new(1, 1);

    // Moving to Registered and back, so a move that comes late cannot undo a revoke. Not _lock: hosts may be slow
    private readonly SemaphoreSlim _moveLock = new(1, 1);

    // Starting a check, so two tabs share one
    private readonly SemaphoreSlim _startLock = new(1, 1);

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private long Ago(TimeSpan span) => Now - (long)span.TotalMilliseconds;

    //
    // Who
    //

    /// <param name="now">What their host says they have; null when it was not asked or could not say</param>
    public async Task<VerifyState> StateAsync(string identity, IdentityOnHost? now)
    {
        if (!options.Enabled || !await access.CanBuyAsync(identity))
        {
            return VerifyState.Closed;
        }
        var verification = await ForAsync(identity);
        var addOn = await PageAddOnAsync(identity);
        if (verification is { RevokedAt: not null } || addOn is { Amount: 0 })
        {
            return VerifyState.Blocked;
        }
        if (verification != null && addOn != null)
        {
            return VerifyState.Verified;
        }
        return now?.PublicWebPresence switch
        {
            null => VerifyState.Unknown,
            true when verification == null && addOn == null && await SharesPlanAsync(identity) => VerifyState.SharedPage,
            true => verification == null && (await AddsToAsync(identity, now) || await IsLeavingPlanAsync(identity))
                ? VerifyState.OfferedMore
                : VerifyState.HasPage,
            // Verified, but an admin took the page away
            false => verification != null ? VerifyState.Blocked : VerifyState.Offered,
        };
    }

    // Whether verifying gives someone with a public page anything more. A host that does not say whether they have email is
    // not taken to say no
    private async Task<bool> AddsToAsync(string identity, IdentityOnHost now) =>
        now.EmailEnabled == false && !await IsEmailOffAsync(identity) || await planStore.RegisteredAsync() is { } registered &&
        (registered.EmailAliases > now.EmailAliasLimit ||
         registered.QuotaBytes > now.PlanQuotaBytes && await grants.CurrentForAsync(identity) is not { IsGroupShare: true });

    /// <summary>Whether an admin turned their email off, which verifying leaves so</summary>
    public async Task<bool> IsEmailOffAsync(string identity) =>
        Entitlement.PublicEmail(await addOns.ListAsync(identity)) is { Amount: 0 };

    /// <summary>Whether their plan and add-ons give them email</summary>
    public async Task<bool> HasEmailAsync(string identity) =>
        await grants.CurrentForAsync(identity) is { } grant &&
        Entitlement.Of(grant, await addOns.ListAsync(identity)).EmailEnabled == true;

    /// <summary>Whether choosing Registered would give someone verified more storage: not what an admin took away</summary>
    public async Task<bool> GivesMoreStorageAsync(string identity)
    {
        var all = await addOns.ListAsync(identity);
        return await planStore.RegisteredAsync() is { } registered &&
               !HasAtLeast(all, AddOnKind.MinimumStorage, registered.QuotaBytes) &&
               MayGive(all, AddOnKind.MinimumStorage, Giving.NewAndMore);
    }

    // Whether what they have now ends soon, with someone else's plan
    private async Task<bool> IsLeavingPlanAsync(string identity) =>
        (await subscriptions.MembershipsOfAsync(identity)).Any(m => m.IsLeaving);

    // Whether the plan they are on, or are leaving, is one someone else pays for
    private async Task<bool> SharesPlanAsync(string identity)
    {
        foreach (var member in await subscriptions.MembershipsOfAsync(identity))
        {
            if ((member.Status == MemberStatus.Active || member.IsLeaving) &&
                await subscriptions.GetAsync(member.SubscriptionId) is { IsActive: true } subscription)
            {
                return subscription.Owner != identity;
            }
        }
        return false;
    }

    /// <summary>Whether they can get a public page, email or more storage by verifying</summary>
    public async Task<bool> IsOfferedAsync(string identity, IdentityOnHost? now) =>
        await StateAsync(identity, now) is VerifyState.Offered or VerifyState.OfferedMore;

    /// <summary>
    /// Whether they must verify before taking a plan at this price: one at $0, which would otherwise give a public page
    /// with no card checked, even when the plan's other terms are paid. Not someone who has a page already, of their own; and one blocked, or whose
    /// host does not say, does not get the plan either: the verify page tells them why
    /// </summary>
    /// <param name="plan">Registered is what verifying gives, so a page of their own is not enough for it</param>
    /// <param name="now">What their host says they have; null when it was not asked or could not say</param>
    public async Task<bool> MustVerifyForAsync(Plan plan, PlanPrice price, string identity, IdentityOnHost? now) =>
        price.AmountCents == 0 &&
        await StateAsync(identity, now) switch
        {
            VerifyState.Offered or VerifyState.SharedPage or VerifyState.Blocked or VerifyState.Unknown => true,
            VerifyState.OfferedMore => plan.IsRegistered,
            _ => false,
        };

    /// <summary>
    /// How someone verified stands; null when they are not. Buying being closed to them does not hide it: they were
    /// verified all the same.
    /// </summary>
    /// <param name="now">What their host says they have; null when it was not asked or could not say</param>
    public async Task<VerifiedStatus?> VerifiedAsync(string identity, IdentityOnHost? now)
    {
        if (!options.Enabled || await ForAsync(identity) is not { RevokedAt: null })
        {
            return null;
        }
        var pageOn = now?.PublicWebPresence;
        return new VerifiedStatus(identity, pageOn, pageOn == false && await PageAddOnAsync(identity) is { Amount: 1 });
    }

    /// <summary>
    /// Sets the public page of someone verified on their host again, where it is off though it should be on. Whether
    /// it is on now; false too when they are not verified, or an admin turned it off.
    /// </summary>
    public async Task<bool> TurnPageOnAsync(string identity)
    {
        if (!options.Enabled || await ForAsync(identity) is not { RevokedAt: null } ||
            await PageAddOnAsync(identity) is not { Amount: 1 })
        {
            return false;
        }
        await SetOnHostAsync(identity);
        return (await plans.LookUpAsync(identity, null)).Identity?.PublicWebPresence == true;
    }

    /// <summary>Whether to show the offer as a page of its own, just after they signed in</summary>
    public async Task<bool> ShouldPromptAsync(string identity)
    {
        if (await StateAsync(identity, null) != VerifyState.Unknown ||
            await store.DismissedSinceAsync(identity, Ago(DismissedFor)))
        {
            return false;
        }
        try
        {
            var located = await plans.LookUpAsync(identity, null).WaitAsync(PromptPatience);
            return await IsOfferedAsync(identity, located.Identity);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public Task DismissAsync(string identity) => store.SetDismissedAsync(identity, Now);

    /// <summary>Whether buying a plan would also verify them</summary>
    public async Task<bool> BuyingVerifiesAsync(string identity) =>
        options.Enabled && await ForAsync(identity) == null && await PageAddOnAsync(identity) is not { Amount: 0 };

    public Task<Verification?> ForAsync(string identity) => store.ForAsync(identity, options.TestMode);

    //
    // The $0 check
    //

    /// <summary>Starts a check with Mollie's card form, or goes on with the one under way: what opens the form</summary>
    /// <param name="keepCard">Whether to keep the card as their saved card, once it verifies them</param>
    public async Task<CardFormSession> StartSessionAsync(string identity, bool keepCard, Func<long, string> returnUrl)
    {
        var check = await CheckAsync(identity, countTry: false);
        await store.SetKeepCardAsync(check.Id, keepCard);
        if (check.SessionId != null && await mollie.GetSessionAsync(check.SessionId) is { Status: "open" } existing)
        {
            logger.LogInformation("Card check {id} (checkout session {session}) gone on with by {identity}", check.Id, existing.Id, identity);
            return new CardFormSession(check.Id, existing.ClientAccessToken);
        }

        var session = await mollie.CreateSessionAsync(check.CustomerId, 0, Description, returnUrl(check.Id),
            WebhookUrl(check), Metadata(check));
        // Counted after: a session Mollie refuses is no try of a card
        await store.AddTryAsync(check.Id);
        await store.SetSessionAsync(check.Id, session.Id);
        logger.LogInformation("Card check {id} (checkout session {session}, customer {customer}) started: {identity}, $0", check.Id,
            session.Id, check.CustomerId, identity);
        return new CardFormSession(check.Id, session.ClientAccessToken);
    }

    /// <summary>
    /// "Save this card for later", ticked or not on Mollie's new card form, which takes the card in frames of its own:
    /// told to the check under way. False when there is none
    /// </summary>
    public async Task<bool> SetKeepCardAsync(string identity, bool keepCard)
    {
        if (await store.OpenCheckAsync(identity, options.TestMode, Ago(CheckReusedFor)) is not { } check)
        {
            return false;
        }
        await store.SetKeepCardAsync(check.Id, keepCard);
        return true;
    }

    /// <summary>The owner's own check; null when there is no such one</summary>
    public async Task<CardCheck?> CheckOfAsync(string identity, long id) =>
        await store.GetCheckAsync(id) is { } check && check.Identity == identity ? check : null;

    /// <summary>Mollie's webhook, whose address names the check. Anyone can call it: only what Mollie says counts</summary>
    public async Task SettleByIdAsync(long id)
    {
        if (await store.GetCheckAsync(id) is { } check)
        {
            await SettleAsync(check);
        }
    }

    /// <summary>Asks Mollie how the check stands, and verifies the identity if the card works</summary>
    public async Task<CardCheckOutcome> SettleAsync(CardCheck check)
    {
        if (OutcomeOf(check) is { } before)
        {
            return before;
        }

        // Every payment on the check's customer is the check's, newest first
        var payments = await mollie.PaymentsOfAsync(check.CustomerId);
        if (payments.FirstOrDefault(p => p is { IsFinal: true, IsPaid: false }) is { } latest && latest.Id != check.MollieId)
        {
            await store.SetProblemAsync(check.Id, latest.Id, latest.Problem);
        }
        foreach (var failed in payments.Where(p => p is { IsFinal: true, IsPaid: false } && _logged.IsFirst(p.Id)))
        {
            logger.LogWarning("Card check {id} ({mollieId}) of {identity} is {status}: {why}", check.Id, failed.Id, check.Identity,
                failed.Status, failed.Why);
        }
        if (payments.Count == 0 && check.SubmittedAt <= Ago(PaymentService.StuckAfter) && await store.SetStuckAsync(check.Id, Now))
        {
            logger.LogError("Card check {id} (checkout session {session}, customer {customer}) got nowhere: {identity} sent the card " +
                            "form, but Mollie made no payment", check.Id, check.SessionId, check.CustomerId, check.Identity);
            await news.PaymentStuckAsync(check.Identity, "The $0 card check");
        }
        if (payments.FirstOrDefault(p => p.IsPaid || p.Status == "authorized") is not { } good)
        {
            // The card form takes card after card on one session, which only Mollie sees
            await store.SetTriesAtLeastAsync(check.Id, payments.Count);
            if (payments.Count >= TriesPerDay)
            {
                logger.LogWarning("Card check {id}: {identity} tried {count} cards, so it is over", check.Id, check.Identity,
                    payments.Count);
                await store.SetStatusAsync(check.Id, CardCheckStatus.Expired);
                await ForgetCardAsync(check);
                return CardCheckOutcome.Declined;
            }
            return payments is [{ IsFinal: false }, ..] ? CardCheckOutcome.Waiting : CardCheckOutcome.Declined;
        }
        var fingerprint = await FingerprintAsync(good);

        CardCheckOutcome outcome;
        await _lock.WaitAsync();
        try
        {
            // Settled meanwhile?
            check = (await store.GetCheckAsync(check.Id))!;
            if (OutcomeOf(check) is { } meanwhile)
            {
                return meanwhile;
            }

            if (fingerprint != null &&
                await store.OthersWithCardAsync(fingerprint, check.Identity, options.TestMode) >= IdentitiesPerCard)
            {
                outcome = CardCheckOutcome.CardUsed;
                await store.SetStatusAsync(check.Id, CardCheckStatus.CardUsed);
            }
            else
            {
                outcome = CardCheckOutcome.Verified;
                // Told at once: should the check fail to be closed, it is settled again, but they are verified already
                if (await VerifyAsync(check.Identity, VerificationMethod.CardCheck, good.Id, fingerprint))
                {
                    await news.CardVerifiedAsync(check.Identity, options.TestMode);
                }
                await store.SetStatusAsync(check.Id, CardCheckStatus.Verified);
            }
        }
        finally
        {
            _lock.Release();
        }

        if (outcome == CardCheckOutcome.Verified && check.KeepCard)
        {
            await KeepCardAsync(check);
        }
        else
        {
            await ForgetCardAsync(check);
        }
        if (outcome == CardCheckOutcome.Verified)
        {
            await SetRegisteredOnHostAsync(check.Identity);
        }
        return outcome;
    }

    private readonly OnceEach _logged = new();

    /// <summary>The worker, every round: checks whose owner and webhook did not come back</summary>
    public async Task SettleOpenAsync()
    {
        if (!options.Enabled)
        {
            return;
        }

        foreach (var check in await store.OpenChecksAsync(options.TestMode, Ago(TimeSpan.FromMinutes(2))))
        {
            // Opening the card form is enough for a check, so most are never finished: asked after while they are new,
            // and once more when they are over
            // One just sent is waited for a little longer, to notice when nothing comes of it
            var isOver = check.CreatedAt < Ago(CheckLifetime) && !(check.SubmittedAt > Ago(PaymentService.StuckAfter));
            if (!isOver && (check.SubmittedAt ?? check.CreatedAt) < Ago(CheckWatchedFor))
            {
                continue;
            }
            try
            {
                if (await SettleAsync(check) is CardCheckOutcome.Waiting or CardCheckOutcome.Declined && isOver)
                {
                    await store.SetStatusAsync(check.Id, CardCheckStatus.Expired);
                }
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                logger.LogWarning("Card check {id}: could not ask Mollie how it stands: {error}", check.Id, e.Message);
                if (check.CreatedAt < Ago(TimeSpan.FromDays(1)))
                {
                    await store.SetStatusAsync(check.Id, CardCheckStatus.Expired);
                }
            }
        }
    }

    /// <summary>
    /// The worker, hourly: gives verified identities what verifying did not give them yet, sets it on the host of those
    /// with no grant to retry it, and finishes taking it back from those no longer verified
    /// </summary>
    public async Task GiveDueAsync()
    {
        if (!options.Enabled)
        {
            return;
        }

        var hasRegistered = await planStore.RegisteredAsync() != null;
        var verified = (await store.ActiveAsync(options.TestMode)).Select(v => v.Identity).ToHashSet();
        foreach (var identity in verified)
        {
            bool isDue;
            await _lock.WaitAsync();
            try
            {
                // Asked again: an admin may have revoked it since the list was read. One whose page an admin turned off gets
                // nothing new
                if (await ForAsync(identity) is not { RevokedAt: null } verification ||
                    await IsPageOffAsync(identity))
                {
                    continue;
                }
                isDue = await GiveAsync(identity, verification.Method, Giving.New);
                var current = await grants.CurrentForAsync(identity);
                isDue |= hasRegistered && MovesToRegistered(current, verification) ||
                         current?.QuotaBytes == null && (await addOns.ListAsync(identity)).Any(a => a.IsActive && IsOurs(a));
            }
            finally
            {
                _lock.Release();
            }
            if (isDue)
            {
                await SetRegisteredOnHostAsync(identity);
            }
        }
        await TakeBackDueAsync(verified);
    }

    // A revoke or reset that stopped half way: its plan is yet to be taken back
    private async Task TakeBackDueAsync(HashSet<string> verified)
    {
        foreach (var grant in (await grants.CurrentAsync()).Where(g =>
                     UpgradePage.SamePlan(g.PlanId, SitePages.RegisteredPlanId) && !verified.Contains(g.Identity)))
        {
            if (IsFromVerifying(grant) ||
                grant.SubscriptionId != null && await ForAsync(grant.Identity) is { RevokedAt: not null })
            {
                await SetFreeOnHostAsync(grant.Identity, "the hourly check");
            }
        }
    }

    // Someone verified on the free plan, unless an admin put them on it since
    private static bool MovesToRegistered(PlanGrant? current, Verification verification) =>
        UpgradePage.SamePlan(SitePages.FreePlanId, current?.PlanId) && !IsAdminsChoice(current!, verification);

    private static bool IsAdminsChoice(PlanGrant grant, Verification verification) =>
        grant is { Source: PlanGrantSource.Admin, MadeBy: not AddedBy } && grant.CreatedAt >= verification.VerifiedAt;

    /// <summary>The worker, hourly: cards of checks that are over, yet to be forgotten</summary>
    public async Task ForgetCardsAsync()
    {
        if (!options.Enabled)
        {
            return;
        }

        foreach (var check in await store.UncleanedChecksAsync(options.TestMode))
        {
            await ForgetCardAsync(check);
        }
    }

    //
    // Buying
    //

    /// <summary>A plan was bought with a card: its buyer is verified too. Never in the way of the purchase.</summary>
    public async Task BoughtAsync(string identity, MolliePayment payment)
    {
        try
        {
            if (payment.IsChargedBack || await ForAsync(identity) != null)
            {
                return;
            }
            string? fingerprint = null;
            try
            {
                fingerprint = await FingerprintAsync(payment);
            }
            catch (Exception e) when (MollieException.IsUnreachable(e))
            {
                // They paid, so it does not matter which card it was
                logger.LogWarning("Could not ask Mollie which card {mollieId} was: {error}", payment.Id, e.Message);
            }
            await _lock.WaitAsync();
            try
            {
                if (!await VerifyAsync(identity, VerificationMethod.Purchase, payment.Id, fingerprint))
                {
                    return;
                }
            }
            finally
            {
                _lock.Release();
            }
            await SetRegisteredOnHostAsync(identity);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not verify {identity} by its purchase ({mollieId})", identity, payment.Id);
        }
    }

    /// <summary>Mollie's webhook for a payment: one that verified someone and was charged back is marked for an admin</summary>
    public async Task CheckDisputeAsync(string mollieId)
    {
        if (await store.ByMollieIdAsync(mollieId) is { DisputedAt: null } verification &&
            verification.TestMode == options.TestMode &&
            (await mollie.GetPaymentAsync(mollieId)).IsChargedBack)
        {
            await store.SetDisputedAsync(verification.Id, Now);
            logger.LogError("{identity} was verified by {mollieId}, which was charged back: revoke it on its admin page?",
                verification.Identity, mollieId);
        }
    }

    //
    // Admins
    //

    /// <summary>Takes the verification back, and what it gave (the plan may still give it); false when there is none</summary>
    public async Task<bool> RevokeAsync(string identity, string by)
    {
        if (await ForAsync(identity) is not { RevokedAt: null } verification)
        {
            return false;
        }
        await _lock.WaitAsync();
        try
        {
            // In this order, so one that stops half way can be done again
            await TakeBackAsync(identity, by);
            await store.SetRevokedAsync(verification.Id, Now, by);
        }
        finally
        {
            _lock.Release();
        }
        await SetFreeOnHostAsync(identity, by);
        return true;
    }

    /// <summary>Undoes <see cref="RevokeAsync"/>; false when it was not revoked</summary>
    public async Task<bool> RestoreAsync(string identity)
    {
        await _lock.WaitAsync();
        try
        {
            if (await ForAsync(identity) is not { RevokedAt: not null } verification)
            {
                return false;
            }
            await store.SetRevokedAsync(verification.Id, null, null);
            await GiveAsync(identity, verification.Method);
        }
        finally
        {
            _lock.Release();
        }
        await SetRegisteredOnHostAsync(identity);
        return true;
    }

    /// <summary>
    /// Forgets that the identity was verified, and takes away what it gave (the plan may still give it), so
    /// its owner is offered it again. False when there is nothing to forget, or its payment was charged back: that is
    /// kept, to be seen.
    /// </summary>
    public async Task<bool> ResetAsync(string identity, string by)
    {
        await _lock.WaitAsync();
        try
        {
            if (await ForAsync(identity) is not { DisputedAt: null } verification)
            {
                return false;
            }
            await TakeBackAsync(identity, by);
            await store.DeleteAsync(verification.Id, identity);
        }
        finally
        {
            _lock.Release();
        }
        await SetFreeOnHostAsync(identity, by);
        return true;
    }

    //
    // The Registered plan
    //

    /// <summary>
    /// Someone verified chose the Registered plan, which may give more now than when they verified: the difference, on the
    /// plan they are on. Nothing for someone not verified.
    /// </summary>
    public async Task RegisterAsync(string identity)
    {
        if (await ForAsync(identity) is not { RevokedAt: null } verification)
        {
            return;
        }
        bool given;
        await _lock.WaitAsync();
        try
        {
            given = await GiveAsync(identity, verification.Method, Giving.NewAndMore);
        }
        finally
        {
            _lock.Release();
        }
        if (given)
        {
            await SetRegisteredOnHostAsync(identity);
        }
    }

    //

    private const string Description = "Raven Hosting card check, nothing is charged";

    // Mollie must reach it, so only on the public site. The payment's own Id would not say which check it is for
    private string? WebhookUrl(CardCheck check) =>
        site.UrlOf($"{PaymentService.WebhookPath}?check={check.Id}");

    private static object Metadata(CardCheck check) => new { check = check.Id, identity = check.Identity };

    // The check under way, or a new one on a Mollie customer of its own
    private async Task<CardCheck> CheckAsync(string identity, bool countTry)
    {
        await _startLock.WaitAsync();
        try
        {
            if (await store.TriesSinceAsync(identity, Ago(TimeSpan.FromDays(1))) >= TriesPerDay)
            {
                throw new TooManyTriesException();
            }
            var check = await store.OpenCheckAsync(identity, options.TestMode, Ago(CheckReusedFor)) ??
                        await store.AddCheckAsync(identity, await mollie.CreateCustomerAsync(identity), options.TestMode, Now);
            if (countTry)
            {
                await store.AddTryAsync(check.Id);
            }
            return check;
        }
        finally
        {
            _startLock.Release();
        }
    }

    // What a check came to, once it is over; null while it is open
    private CardCheckOutcome? OutcomeOf(CardCheck check) => check.Status switch
    {
        CardCheckStatus.Verified => CardCheckOutcome.Verified,
        CardCheckStatus.CardUsed => CardCheckOutcome.CardUsed,
        CardCheckStatus.Open when check.TestMode == options.TestMode => null,
        _ => CardCheckOutcome.Declined,
    };

    // They asked to keep the card: the check's customer becomes theirs, for buying and renewals, and is never deleted
    private async Task KeepCardAsync(CardCheck check)
    {
        try
        {
            await savedCards.AdoptAsync(check.Identity, check.CustomerId);
        }
        catch (Exception e) when (MollieException.IsUnreachable(e))
        {
            logger.LogWarning("Card check {id}: kept, but could not take off the cards {identity} saved before: {error}",
                check.Id, check.Identity, e.Message);
        }
        await store.SetKeptAsync(check.Id, Now);
        logger.LogInformation("Card check {id}: {identity} kept the card", check.Id, check.Identity);
    }

    // Deletes the check's customer at Mollie, and with it the card saved on it, so it can never be charged
    private async Task ForgetCardAsync(CardCheck check)
    {
        try
        {
            await mollie.DeleteCustomerAsync(check.CustomerId);
            await store.SetCustomerDeletedAsync(check.Id, Now);
        }
        catch (Exception e) when (MollieException.IsUnreachable(e))
        {
            logger.LogWarning("Card check {id}: could not delete its customer at Mollie, will try again: {error}", check.Id,
                e.Message);
        }
    }

    // Which card paid, which counts towards the identities it may verify; null when Mollie does not say
    private async Task<string?> FingerprintAsync(MolliePayment payment)
    {
        string? fingerprint = null;
        if (payment is { CustomerId: { } customer, MandateId: { } mandate })
        {
            try
            {
                fingerprint = await mollie.CardFingerprintAsync(customer, mandate);
            }
            catch (MollieException e) when (e.NotFound)
            {
            }
        }
        if (fingerprint == null)
        {
            logger.LogWarning("Mollie did not say which card {mollieId} was, so the limit on identities per card misses it",
                payment.Id);
        }
        return fingerprint;
    }

    // Under the lock; false when they were verified before, revoked or not. What it gives first, so one who is verified has it
    private async Task<bool> VerifyAsync(string identity, string method, string mollieId, string? fingerprint)
    {
        if (await ForAsync(identity) != null)
        {
            return false;
        }
        await GiveAsync(identity, method);
        await store.AddAsync(identity, method, mollieId, fingerprint, options.TestMode, Now);
        logger.LogInformation("{identity} is verified by {method} ({mollieId})", identity, method, mollieId);
        return true;
    }

    // A public page, email, and at least the storage and aliases of the Registered plan; whether anything was given. What
    // they have for good already, or an admin turned off, is left
    private async Task<bool> GiveAsync(string identity, string method, Giving giving = Giving.All)
    {
        var all = await addOns.ListAsync(identity);
        var registered = await planStore.RegisteredAsync();
        var isGiven = await GiveOnAsync(AddOnKind.PublicWebPresence, Entitlement.PublicPage(all));
        isGiven |= await GiveOnAsync(AddOnKind.PublicEmail, Entitlement.PublicEmail(all));
        isGiven |= await GiveAtLeastAsync(AddOnKind.MinimumStorage, registered?.QuotaBytes ?? 0);
        isGiven |= await GiveAtLeastAsync(AddOnKind.MinimumEmailAliases, registered?.EmailAliases ?? 0);
        return isGiven;

        async Task<bool> GiveOnAsync(string kind, AddOn? now) =>
            now is not ({ Amount: 0 } or { EndsAt: null }) && await AddAsync(kind, 1);

        async Task<bool> GiveAtLeastAsync(string kind, long amount) =>
            amount > 0 && !HasAtLeast(all, kind, amount) && await AddAsync(kind, amount);

        async Task<bool> AddAsync(string kind, long amount)
        {
            if (!MayGive(all, kind, giving))
            {
                return false;
            }
            await addOns.AddAsync(identity, kind, amount, $"Verified by {method}", null, AddedBy, Now);
            return true;
        }
    }

    private static bool HasAtLeast(List<AddOn> all, string kind, long amount) =>
        all.Any(a => a.IsActive && a.Kind == kind && a.Amount >= amount);

    private static bool MayGive(List<AddOn> all, string kind, Giving giving)
    {
        var before = all.Where(a => a.Kind == kind && IsOurs(a)).ToList();
        return before.Count == 0 || giving == Giving.All || giving == Giving.NewAndMore && before.Any(a => a.IsActive);
    }

    private enum Giving
    {
        All,

        /// <summary>Only what verifying never gave them</summary>
        New,

        /// <summary>That, and more of what they still have of it; not what an admin took away</summary>
        NewAndMore,
    }

    private async Task TakeBackAsync(string identity, string by)
    {
        foreach (var addOn in (await addOns.ListAsync(identity)).Where(a => a.IsActive && IsOurs(a)))
        {
            await addOns.RemoveAsync(identity, addOn.Id, by, Now);
        }
    }

    private static bool IsOurs(AddOn addOn) => addOn.AddedBy == AddedBy;

    private async Task<AddOn?> PageAddOnAsync(string identity) =>
        Entitlement.PublicPage(await addOns.ListAsync(identity));

    // Tells the host. One that cannot be reached is set right by the grant's own retries, or the daily reconcile;
    // an identity with no grant, by GiveDueAsync
    private async Task SetOnHostAsync(string identity)
    {
        if (await plans.ReapplyAsync(identity) == null)
        {
            await GrantPresentAsync(identity);
        }
    }

    // By an admin: turned off, or taken away
    private async Task<bool> IsPageOffAsync(string identity)
    {
        var all = await addOns.ListAsync(identity);
        return Entitlement.PublicPage(all) is { Amount: 0 } || Entitlement.IsTakenAway(all, AddOnKind.PublicWebPresence);
    }

    private Task<PlanGrant?> GrantPresentAsync(string identity) =>
        plans.GrantPresentAsync(identity, "Kept its plan, to add to it", AddedBy);

    // The note of the grant that moves someone to Registered, by which revoking knows it
    private const string MovedNote = "Verified";

    // The same for someone verified, who moves from the free plan to Registered, keeping what they had more of
    private async Task SetRegisteredOnHostAsync(string identity)
    {
        await _moveLock.WaitAsync();
        try
        {
            if (await ForAsync(identity) is not { RevokedAt: null } verification)
            {
                return;
            }
            var before = await grants.CurrentForAsync(identity);
            var current = before ?? await GrantPresentAsync(identity);
            if (current == null)
            {
                return;
            }
            // An old grant does not say how much storage it gave, which the minimum is compared with and revoking gives back:
            // its host does
            if (current.QuotaBytes == null &&
                (await plans.LookUpAsync(identity, current.Host)).Identity?.QuotaBytes is { } quota)
            {
                await grants.SetQuotaAsync(current.Id, quota);
                current = current with { QuotaBytes = quota };
            }
            if (MovesToRegistered(current, verification) && current.QuotaBytes is { } had &&
                await planStore.RegisteredAsync() is { } registered)
            {
                var all = await addOns.ListAsync(identity);
                await plans.GrantAsync(identity, registered.Id, PlanGrantSource.Admin, null, current.Host, MovedNote, AddedBy,
                    Math.Max(registered.QuotaBytes, had),
                    publicEmail: !Entitlement.IsTakenAway(all, AddOnKind.PublicEmail) &&
                                 (registered.PublicEmail || current.PublicEmail == true),
                    emailAliases: Math.Max(registered.EmailAliases, current.EmailAliases ?? 0),
                    publicWebPresence: !Entitlement.IsTakenAway(all, AddOnKind.PublicWebPresence) &&
                                       (registered.PublicWebPresence || current.PublicWebPresence == true),
                    after: current.Id);
            }
            else if (before != null)
            {
                await plans.ReapplyAsync(identity);
            }
        }
        finally
        {
            _moveLock.Release();
        }
    }

    // Of a Registered: whether verifying gave it, itself or when a paid plan ended
    private static bool IsFromVerifying(PlanGrant registered) =>
        registered is { Source: PlanGrantSource.Expiry } or { MadeBy: AddedBy, Note: MovedNote };

    // The same for someone no longer verified, who goes from Registered back to the free plan, with what they had on it
    private async Task SetFreeOnHostAsync(string identity, string by)
    {
        await _moveLock.WaitAsync();
        try
        {
            // Restored, or verified again, since
            if (await ForAsync(identity) is { RevokedAt: null })
            {
                return;
            }
            var history = await grants.ListAsync(identity, null);
            var current = history.FirstOrDefault();
            if (current == null || !UpgradePage.SamePlan(current.PlanId, SitePages.RegisteredPlanId) ||
                await planStore.GetAsync(SitePages.FreePlanId) is not { } free)
            {
                await SetOnHostAsync(identity);
                return;
            }
            // Registered was bought at $0 once
            if (current.SubscriptionId is { } id && await subscriptions.GetAsync(id) is { IsActive: true, PriceCents: 0 })
            {
                await subscriptionService.EndNowAsync(id, by);
                return;
            }
            // One an invitation code or an admin gave is not verifying's to take
            if (!IsFromVerifying(current))
            {
                await SetOnHostAsync(identity);
                return;
            }
            var had = history.Skip(1).FirstOrDefault() is { } last && UpgradePage.SamePlan(last.PlanId, free.Id) ? last : null;
            await plans.GrantAsync(identity, free.Id, PlanGrantSource.Admin, null, current.Host, $"No longer verified, by {by}",
                AddedBy, had?.QuotaBytes, publicEmail: had?.PublicEmail, emailAliases: had?.EmailAliases,
                publicWebPresence: had?.PublicWebPresence, after: current.Id);
        }
        finally
        {
            _moveLock.Release();
        }
    }
}

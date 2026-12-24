using Homebase.SignupGuard;
using Homebase.SignupGuard.Chat;

namespace Raven.Hosting;

/// <summary>
/// Tells the chat group of each new identity, plan bought and card verified (README, "Chat alerts"). Never in the way of them: what
/// goes wrong here is only logged.
/// </summary>
public class ChatNews(SignupGuardService guard, ChatAlerts chat, UpgradeOptions site, MollieOptions mollie, PerIdentity limits, TimeProvider time, ILogger<ChatNews> logger)
{
    public const int MostSignupsPerHour = 30;
    public const int MostPurchasesPerHour = 30;
    public const int MostVerifiedPerHour = 30;
    public const int MostStuckPerHour = 10;

    // While the chat identity cannot be reached
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan GivenUpAfter = TimeSpan.FromHours(6);

    // What noting it may hold up a sign-up or a payment; it goes on after that
    private static readonly TimeSpan NotingPatience = TimeSpan.FromSeconds(2);

    // One at a time, so nothing is posted twice
    private readonly SemaphoreSlim _sending = new(1, 1);
    private DateTimeOffset _notBefore;
    private (long Id, Allowed Allowed)? _decided;
    private long? _posted;

    private readonly HourlyAllowance _signups = new(MostSignupsPerHour, time);
    private readonly HourlyAllowance _purchases = new(MostPurchasesPerHour, time);
    private readonly HourlyAllowance _verified = new(MostVerifiedPerHour, time);
    private readonly HourlyAllowance _stuck = new(MostStuckPerHour, time);

    public Task SignedUpAsync(string identity, InvitationCode code, Plan? plan) => TryAsync(() =>
        guard.NoteSignupAsync(identity, InvitationCodeFormat.Normalize(code.Code),
        [
            ("code", code.Code), ("uses_left", $"{code.UsesLeft}"),
            ("code_from", string.IsNullOrEmpty(code.Owner) ? code.Source : $"{code.Owner} ({code.Source})"),
            ("plan", plan != null ? $"{plan.Name}, {plan.Storage}" : code.PlanId ?? "none"),
        ]));

    public Task SignupFailedAsync(string code, string identity) => TryAsync(() =>
        guard.ForgetSignupAsync(InvitationCodeFormat.Normalize(code)!, identity));

    /// <param name="was">The plan it replaces, if any</param>
    public Task BoughtAsync(string identity, Plan plan, PlanPrice price, string paidBy, string? was) => TryAsync(() =>
        guard.NoteNewsAsync(GuardAlert.Purchase, identity,
        [
            ("plan", $"{plan.Name}, {plan.Storage}"), ("price", price.Text), ("paid_by", paidBy switch
            {
                PaymentService.PaidBy => mollie.TestMode ? "a test card, no real payment" : "card",
                InvoicePaidBy.TestCheckout => "the test checkout, no real payment",
                _ => paidBy,
            }),
            .. was != null && was != plan.Name ? new[] { ("was", was) } : [],
        ]));

    /// <summary>A $0 card check verified them; buying a plan does too, but that is told as the purchase</summary>
    public Task CardVerifiedAsync(string identity, bool testMode) => TryAsync(() =>
        guard.NoteNewsAsync(GuardAlert.CardVerified, identity, [("test", testMode ? "yes" : "no")]));
    /// <param name="what">What the card form was for, as people read it</param>
    public Task PaymentStuckAsync(string identity, string what) => TryAsync(() =>
        // Once an hour for each: the Payments page has them all
        limits.Stuck(identity) == Allowed.Yes
            ? guard.NoteNewsAsync(GuardAlert.PaymentStuck, identity, [("what", what)])
            : Task.CompletedTask);

    /// <summary>Posts what is due. What cannot be posted is tried again later, and the rest waits behind it.</summary>
    public async Task SendAsync(CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            if (await guard.DropNewsAsync(time.GetUtcNow() - GivenUpAfter) is > 0 and var dropped)
            {
                logger.LogError("{count} news for the chat group could not be posted for {hours} hours and are given up on",
                    dropped, GivenUpAfter.TotalHours);
            }
            while (time.GetUtcNow() >= _notBefore && await guard.NextNewsAsync() is { } news)
            {
                // Posted before, when it could not be taken out of the database
                if (_posted != news.Id && !await TrySendAsync(news, cancellationToken))
                {
                    _notBefore = time.GetUtcNow() + RetryAfter;
                    return;
                }
                _posted = news.Id;
                await guard.NewsDoneAsync(news.Id);
            }
        }
        finally
        {
            _sending.Release();
        }
    }

    private async Task<bool> TrySendAsync(GuardNews news, CancellationToken cancellationToken)
    {
        try
        {
            // First, so what is not posted takes nobody's place
            if (!await chat.IsWantedAsync(news.Alert))
            {
                return true;
            }
            var (allowance, many) = news.Alert.Event switch
            {
                GuardAlert.NewIdentity => (_signups, GuardAlert.NewIdentitiesMany),
                GuardAlert.CardVerified => (_verified, GuardAlert.CardsVerifiedMany),
                GuardAlert.PaymentStuck => (_stuck, GuardAlert.PaymentsStuckMany),
                _ => (_purchases, GuardAlert.PurchasesMany),
            };
            // A next try is not counted again
            if (_decided?.Id != news.Id)
            {
                _decided = (news.Id, allowance.Next(news.NotedAt));
            }
            switch (_decided.Value.Allowed)
            {
                case Allowed.No:
                    return true;
                case Allowed.SayMore:
                    return await chat.TrySendAsync(new GuardAlert(many, []), cancellationToken);
            }
            var identity = news.Alert.Fields.Single(f => f.Name == "identity").Value;
            return await chat.TrySendAsync(site.UrlOf($"{AdminPages.Root}/subscriptions/{Uri.EscapeDataString(identity)}") is { } link
                ? news.Alert with { Fields = [.. news.Alert.Fields, ("link", link)] }
                : news.Alert, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(e, "News {id} was not posted to the chat group", news.Id);
            return false;
        }
    }

    private async Task TryAsync(Func<Task> note)
    {
        var noting = Task.Run(async () =>
        {
            try
            {
                await note();
            }
            catch (Exception e)
            {
                logger.LogError(e, "News for the chat group was not kept");
            }
        });
        await Task.WhenAny(noting, Task.Delay(NotingPatience));
    }
}

/// <summary>Posts the news for the chat group as it falls due</summary>
public class ChatNewsWorker(ChatNews news, TimeProvider time, ILogger<ChatNewsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(Every, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await news.SendAsync(stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(e, "Could not post the news to the chat group");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

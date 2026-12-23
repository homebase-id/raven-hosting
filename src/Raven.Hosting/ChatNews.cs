using Homebase.SignupGuard;
using Homebase.SignupGuard.Chat;

namespace Raven.Hosting;

/// <summary>
/// Tells the chat group of each new identity, plan bought and card verified (README, "Chat alerts"). Never in the way of them: what
/// goes wrong here is only logged.
/// </summary>
public class ChatNews(SignupGuardService guard, ChatAlerts chat, UpgradeOptions site, TimeProvider time, ILogger<ChatNews> logger)
{
    public const int MostSignupsPerHour = 30;
    public const int MostPurchasesPerHour = 30;
    public const int MostVerifiedPerHour = 30;

    private readonly HourlyAllowance _signups = new(MostSignupsPerHour, time);
    private readonly HourlyAllowance _purchases = new(MostPurchasesPerHour, time);
    private readonly HourlyAllowance _verified = new(MostVerifiedPerHour, time);

    public Task SignedUpAsync(string identity, InvitationCode code, Plan? plan) => TryAsync(() =>
        guard.NoteSignupAsync(identity, InvitationCodeFormat.Normalize(code.Code),
        [
            ("code", code.Code), ("uses_left", $"{code.UsesLeft}"),
            ("code_from", string.IsNullOrEmpty(code.Owner) ? code.Source : $"{code.Owner} ({code.Source})"),
            ("plan", plan != null ? $"{plan.Name}, {plan.Storage}" : code.PlanId ?? "none"),
        ]));

    /// <param name="identity">Whose it was, if the host says</param>
    public Task SignupFailedAsync(string? code, string? identity) => TryAsync(() =>
        InvitationCodeFormat.Normalize(code) is { } normalized
            ? guard.ForgetSignupAsync(normalized, DomainNames.Normalize(identity))
            : Task.CompletedTask);

    /// <param name="was">The plan it replaces, if any</param>
    public Task BoughtAsync(string identity, Plan plan, PlanPrice price, string paidBy, string? was) => TryAsync(() =>
        guard.NoteNewsAsync(GuardAlert.Purchase, identity,
        [
            ("plan", $"{plan.Name}, {plan.Storage}"), ("price", price.Text), ("paid_by", paidBy switch
            {
                PaymentService.PaidBy => "card",
                InvoicePaidBy.TestCheckout => "the test checkout, no real payment",
                _ => paidBy,
            }),
            .. was != null && was != plan.Name ? new[] { ("was", was) } : [],
        ]));

    /// <summary>A $0 card check verified them; buying a plan does too, but that is told as the purchase</summary>
    public Task CardVerifiedAsync(string identity, bool testMode) => TryAsync(() =>
        guard.NoteNewsAsync(GuardAlert.CardVerified, identity, [("test", testMode ? "yes" : "no")]));

    /// <summary>Posts what is due</summary>
    public async Task SendAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && await guard.TakeNewsAsync() is { } news)
        {
            try
            {
                await SendAsync(news, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(e, "One of the news was not posted to the chat group");
            }
        }
    }

    private async Task SendAsync(GuardAlert news, CancellationToken cancellationToken)
    {
        var (allowance, many) = news.Event switch
        {
            GuardAlert.NewIdentity => (_signups, GuardAlert.NewIdentitiesMany),
            GuardAlert.CardVerified => (_verified, GuardAlert.CardsVerifiedMany),
            _ => (_purchases, GuardAlert.PurchasesMany),
        };
        switch (allowance.Next())
        {
            case Allowed.No:
                return;
            case Allowed.SayMore:
                await chat.SendAsync(new GuardAlert(many, []), cancellationToken);
                return;
        }
        var identity = news.Fields.Single(f => f.Name == "identity").Value;
        await chat.SendAsync(site.UrlOf($"{AdminPages.Root}/subscriptions/{Uri.EscapeDataString(identity)}") is { } link
            ? news with { Fields = [.. news.Fields, ("link", link)] }
            : news, cancellationToken);
    }

    private async Task TryAsync(Func<Task> note)
    {
        try
        {
            await note();
        }
        catch (Exception e)
        {
            logger.LogError(e, "News for the chat group was not kept");
        }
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

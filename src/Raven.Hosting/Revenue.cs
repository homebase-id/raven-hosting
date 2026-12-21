namespace Raven.Hosting;

/// <summary>One month on the revenue page: invoices paid (any way) and refunds given, in cents</summary>
public record RevenueMonth(string Month, long PaidCents, int Paid, long RefundedCents, int Refunds);

/// <summary>
/// Money in, for the admin revenue page: the last 12 months (this one first), what the running paid subscriptions bring
/// in a month (each price ÷ its months), and the saved-card renewals that failed this month. UTC months.
/// </summary>
public record RevenueReport(List<RevenueMonth> Months, long MonthlyCents, int Running, long FailedRenewals)
{
    public static async Task<RevenueReport> BuildAsync(SubscriptionStore subscriptions, PaymentStore payments,
        DateTimeOffset now)
    {
        var first = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var since = first.AddMonths(-11).ToUnixTimeMilliseconds();
        var paidTask = subscriptions.PaidInvoicesSinceAsync(since);
        var refundsTask = payments.RefundsAsync(since: since);
        var runningTask = subscriptions.ListAsync(activeOnly: true);
        var failedTask = payments.FailedRenewalsSinceAsync(first.ToUnixTimeMilliseconds());
        await Task.WhenAll(paidTask, refundsTask, runningTask, failedTask);

        static string MonthOf(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM");
        var paid = paidTask.Result.Where(i => i.AmountCents > 0).ToLookup(i => MonthOf(i.PaidAt!.Value));
        var refunded = refundsTask.Result.Values.ToLookup(r => MonthOf(r.CreatedAt));
        var running = runningTask.Result.Where(s => s.PriceCents > 0 && s.TermMonths > 0).ToList();

        var months = Enumerable.Range(0, 12)
            .Select(i => first.AddMonths(-i).ToString("yyyy-MM"))
            .Select(month => new RevenueMonth(month, paid[month].Sum(i => i.AmountCents), paid[month].Count(),
                refunded[month].Sum(r => r.AmountCents), refunded[month].Count()))
            .ToList();
        return new RevenueReport(months, (long)Math.Round(running.Sum(s => (decimal)s.PriceCents / s.TermMonths)),
            running.Count, failedTask.Result);
    }
}

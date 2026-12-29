using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>
/// A card payment asked of Mollie: buying a plan (<see cref="PaymentKind.Purchase"/>), an invoice charged to the saved
/// card or paid with a new one (<see cref="PaymentKind.Invoice"/>), or a $0 one to save a card
/// (<see cref="PaymentKind.Card"/>). Kept so a payment Mollie reports paid is applied once, whether the payer's return,
/// the webhook or the worker hears of it first.
/// </summary>
/// <param name="MollieId">Mollie's <c>tr_</c> Id; null for the moment between asking Mollie and hearing back</param>
/// <param name="Host">For a purchase: the host the buyer was on, a hint for setting the plan</param>
/// <param name="Status">Mollie's status as last heard, or <c>error</c> when Mollie refused to make the payment</param>
/// <param name="AppliedAt">When the purchase was made or the invoice paid with it</param>
/// <param name="SubscriptionId">For a purchase, the subscription it made or changed, once applied</param>
/// <param name="SessionId">For a purchase with Mollie's new card form, its <c>sess_</c> checkout session; Mollie makes the
/// payment, and a new one for each try, so MollieId is the latest heard of</param>
/// <param name="Problem">Why it failed, or why a paid one could not be applied (it needs refunding)</param>
/// <param name="CustomerId">The Mollie customer it was made on; null for payments from before this was kept</param>
/// <param name="SavedCard">Charged to the saved card, with no card form: a renewal, or "Pay with Visa ending 4242"</param>
/// <param name="MadeBy">Who asked for a saved-card charge by hand (<c>admin:&lt;identity&gt;</c>); null for the worker and
/// the owner. The worker's tries for an invoice do not count those</param>
/// <param name="SubmittedAt">When the buyer last pressed the button on Mollie's card form, as their browser told</param>
/// <param name="StuckAt">When it was noticed that Mollie made no payment after that</param>
public record CardPayment(
    long Id,
    string? MollieId,
    string Kind,
    string Identity,
    string PlanId,
    int TermMonths,
    long AmountCents,
    long? InvoiceId,
    string? Host,
    string Status,
    long CreatedAt,
    long? AppliedAt,
    long? SubscriptionId,
    string? Problem,
    string? SessionId,
    string? CustomerId = null,
    bool SavedCard = false,
    string? MadeBy = null,
    long? SubmittedAt = null,
    long? StuckAt = null)
{
    public PlanPrice Price => new(TermMonths, AmountCents);

    /// <summary>The status of one paid but not applied, whose money was given back: it is never applied</summary>
    public const string Refunded = "refunded";

    /// <summary>Mollie may still make it paid</summary>
    public bool IsInFlight => Status is "new" or "open" or "pending" or "authorized";

    /// <summary>The statuses of one that did not go through: Mollie's, or <c>error</c> when Mollie refused to make it</summary>
    public static readonly string[] FailedStatuses = ["failed", "error", "expired", "canceled"];
}

/// <summary>
/// A payment Mollie took that someone must look at, most likely to refund it: paid but not applied, or paid twice
/// </summary>
/// <param name="PaymentId">The payment here it was for</param>
/// <param name="MollieId">Mollie's payment that took the money: for a second payment on a checkout, not the one kept with
/// the payment here</param>
/// <param name="Identity">Who paid: the identity of the payment here</param>
/// <param name="ResolvedAt">When it was refunded or marked resolved; null while open</param>
/// <param name="Refunded">Whether its Mollie payment was refunded</param>
public record PaymentAlert(long Id, long PaymentId, string Identity, string MollieId, long AmountCents, string Reason,
    long CreatedAt, long? ResolvedAt, string? ResolvedBy, bool Refunded);

/// <summary>Money given back for one of Mollie's payments, in full, from the admin pages</summary>
/// <param name="RefundId">Mollie's <c>re_</c> Id; empty while it is being asked of Mollie (written first, so a refund
/// Mollie made is never lost, and a second is never asked for)</param>
public record CardRefund(long Id, string MolliePaymentId, string RefundId, string Identity, long AmountCents,
    long CreatedAt, string MadeBy)
{
    public bool IsPending => RefundId == "";
}

public static class PaymentKind
{
    public const string Purchase = "purchase";
    public const string Invoice = "invoice";

    /// <summary>A $0 payment on the owner's own customer, only to save a new card (Your plan, "Add a new card")</summary>
    public const string Card = "card";
}

/// <summary>
/// What is known here of an owner's saved card, written whenever Mollie is asked about it: for the admin lists and the
/// renewals report, which do not ask Mollie for every row. Mollie's answer, when asked, is the truth
/// </summary>
/// <param name="How">How it was saved: verifying, purchase, invoice or account (Your plan); null when not known</param>
/// <param name="RemovedAt">When it was taken off, or found gone; null while saved</param>
public record SavedCardRecord(
    string Identity,
    string CustomerId,
    string? MandateId,
    string? Label,
    string? LastDigits,
    DateOnly? Expires,
    string? How,
    bool TestMode,
    long UpdatedAt,
    long? RemovedAt)
{
    public bool IsSaved => RemovedAt == null && MandateId != null;

    public MollieCard? Card => IsSaved ? new MollieCard(MandateId!, Label, LastDigits, Expires) : null;
}

/// <summary>Card payments and the Mollie customer each identity pays as, in the same SQLite file as the rest</summary>
public class PaymentStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;

    public PaymentStore(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = Sqlite.ConnectionString(databasePath);
    }

    //
    // Customers
    //

    public async Task<string?> CustomerOfAsync(string identity)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT customer_id FROM mollie_customers WHERE identity = @identity;";
        command.Parameters.AddWithValue("@identity", identity);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task SetCustomerAsync(string identity, string customerId, long now)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO mollie_customers (identity, customer_id, created_at) VALUES (@identity, @customer, @now)
            ON CONFLICT(identity) DO UPDATE SET customer_id = excluded.customer_id;
            """;
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@customer", customerId);
        command.Parameters.AddWithValue("@now", now);
        await command.ExecuteNonQueryAsync();
    }

    //
    // Saved cards, as last heard from Mollie
    //

    public async Task<SavedCardRecord?> SavedCardOfAsync(string identity) =>
        (await SavedCardsAsync(" WHERE identity = @identity", ("@identity", identity))).FirstOrDefault();

    /// <summary>Every identity's record, saved or not, made with the key in use (test or live)</summary>
    public async Task<Dictionary<string, SavedCardRecord>> SavedCardsAsync(bool testMode) =>
        (await SavedCardsAsync(" WHERE test_mode = @test", ("@test", testMode))).ToDictionary(r => r.Identity);

    public async Task SetSavedCardAsync(SavedCardRecord record)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO saved_cards (identity, customer_id, mandate_id, label, last_digits, expires, how, test_mode,
                                     updated_at, removed_at)
            VALUES (@identity, @customer, @mandate, @label, @digits, @expires, @how, @test, @updated, @removed)
            ON CONFLICT(identity) DO UPDATE SET customer_id = excluded.customer_id, mandate_id = excluded.mandate_id,
                label = excluded.label, last_digits = excluded.last_digits, expires = excluded.expires,
                how = excluded.how, test_mode = excluded.test_mode, updated_at = excluded.updated_at,
                removed_at = excluded.removed_at;
            """;
        command.Parameters.AddWithValue("@identity", record.Identity);
        command.Parameters.AddWithValue("@customer", record.CustomerId);
        command.Parameters.AddWithValue("@mandate", (object?)record.MandateId ?? DBNull.Value);
        command.Parameters.AddWithValue("@label", (object?)record.Label ?? DBNull.Value);
        command.Parameters.AddWithValue("@digits", (object?)record.LastDigits ?? DBNull.Value);
        command.Parameters.AddWithValue("@expires", (object?)record.Expires?.ToString("yyyy-MM-dd") ?? DBNull.Value);
        command.Parameters.AddWithValue("@how", (object?)record.How ?? DBNull.Value);
        command.Parameters.AddWithValue("@test", record.TestMode);
        command.Parameters.AddWithValue("@updated", record.UpdatedAt);
        command.Parameters.AddWithValue("@removed", (object?)record.RemovedAt ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<SavedCardRecord>> SavedCardsAsync(string where, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT identity, customer_id, mandate_id, label, last_digits, expires, how, test_mode, updated_at, removed_at " +
            $"FROM saved_cards{where};";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<SavedCardRecord>();
        while (await reader.ReadAsync())
        {
            list.Add(new SavedCardRecord(reader.GetString(0), reader.GetString(1), reader.GetStringOrNull(2), reader.GetStringOrNull(3), reader.GetStringOrNull(4),
                DateOnly.TryParseExact(reader.GetStringOrNull(5), "yyyy-MM-dd", out var expires) ? expires : null, reader.GetStringOrNull(6),
                reader.GetBoolean(7), reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9)));
        }
        return list;
    }

    //
    // Payments
    //

    /// <summary>A payment about to be asked of Mollie, status <c>new</c></summary>
    public async Task<CardPayment> AddAsync(string kind, string identity, string planId, PlanPrice price, long? invoiceId,
        string? host, long now, string? customerId = null, bool savedCard = false, string? madeBy = null)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO card_payments (kind, identity, plan_id, term_months, amount_cents, invoice_id, host, status,
                                       created_at, customer_id, saved_card, made_by)
            VALUES (@kind, @identity, @planId, @months, @cents, @invoice, @host, 'new', @now, @customer, @savedCard, @madeBy)
            RETURNING id;
            """;
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@planId", planId);
        command.Parameters.AddWithValue("@months", price.Months);
        command.Parameters.AddWithValue("@cents", price.AmountCents);
        command.Parameters.AddWithValue("@invoice", (object?)invoiceId ?? DBNull.Value);
        command.Parameters.AddWithValue("@host", (object?)host ?? DBNull.Value);
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@customer", (object?)customerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@savedCard", savedCard ? 1 : 0);
        command.Parameters.AddWithValue("@madeBy", (object?)madeBy ?? DBNull.Value);
        return (await GetAsync((long)(await command.ExecuteScalarAsync())!))!;
    }

    public async Task<CardPayment?> GetAsync(long id) =>
        (await SelectAsync(" WHERE id = @id", ("@id", id))).FirstOrDefault();

    public async Task<CardPayment?> ByMollieIdAsync(string mollieId) =>
        (await SelectAsync(" WHERE mollie_id = @mollie", ("@mollie", mollieId))).FirstOrDefault();

    /// <summary>
    /// The identity's latest payment of this kind, for this at this price (and this invoice, if any), that is on a checkout
    /// session, not yet paid for
    /// </summary>
    public async Task<CardPayment?> UnusedSessionAsync(string kind, string identity, string planId, PlanPrice price,
        long? invoiceId, string customerId, long after) =>
        (await SelectAsync(" WHERE kind = @kind AND session_id IS NOT NULL AND status = 'new' AND identity = @identity " +
                           "AND plan_id = @planId AND term_months = @months AND amount_cents = @cents " +
                           "AND invoice_id IS @invoice AND customer_id = @customer AND created_at > @after " +
                           "ORDER BY id DESC LIMIT 1",
            ("@kind", kind), ("@identity", identity), ("@planId", planId), ("@months", price.Months),
            ("@cents", price.AmountCents), ("@invoice", (object?)invoiceId ?? DBNull.Value), ("@customer", customerId),
            ("@after", after)))
        .FirstOrDefault();

    /// <summary>
    /// Purchases on a checkout session that may yet be paid, made between the times given: the worker asks after them. A
    /// failed one counts until its session expires, as the buyer can try another card on it; one just sent counts anyway.
    /// </summary>
    public Task<List<CardPayment>> OpenSessionsAsync(long after, long before) =>
        SelectAsync(" WHERE session_id IS NOT NULL AND applied_at IS NULL AND status NOT IN ('paid', 'error', 'refunded') " +
                    "AND (status <> 'expired' AND created_at > @after OR submitted_at > @after AND stuck_at IS NULL) " +
                    "AND created_at < @before ORDER BY id", ("@after", after), ("@before", before));

    /// <summary>Every one made since then, newest first</summary>
    public Task<List<CardPayment>> SinceAsync(long since) =>
        SelectAsync(" WHERE created_at >= @since ORDER BY id DESC", ("@since", since));

    /// <summary>The card form was submitted; false when the identity has no such checkout session, or it is done</summary>
    public async Task<bool> SetSubmittedAsync(long id, string identity, long now)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE card_payments SET submitted_at = @now " +
                              "WHERE id = @id AND identity = @identity AND session_id IS NOT NULL AND applied_at IS NULL;";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@now", now);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>Marks a submitted one that Mollie made no payment for; false when it was marked before</summary>
    public async Task<bool> SetStuckAsync(long id, long now)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE card_payments SET stuck_at = @now WHERE id = @id AND stuck_at IS NULL;";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@now", now);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    /// <summary>
    /// The identity's latest purchase of this at this price with their saved card, made after the time given and not
    /// failed: a second click on "Pay" with the saved card goes on with it rather than charging again
    /// </summary>
    public async Task<CardPayment?> RecentCardPurchaseAsync(string identity, string planId, PlanPrice price, long after) =>
        (await SelectAsync(" WHERE kind = 'purchase' AND saved_card = 1 AND identity = @identity AND plan_id = @planId " +
                           "AND term_months = @months AND amount_cents = @cents AND created_at > @after " +
                           "AND status IN ('new', 'open', 'pending', 'authorized', 'paid') ORDER BY id DESC LIMIT 1",
            ("@identity", identity), ("@planId", planId), ("@months", price.Months), ("@cents", price.AmountCents),
            ("@after", after)))
        .FirstOrDefault();

    /// <summary>The owner's tries with a new card on Your plan (saving one, or paying an invoice) since the time given</summary>
    public async Task<long> NewCardTriesSinceAsync(string identity, long since) =>
        (await SelectAsync(" WHERE kind IN ('card', 'invoice') AND saved_card = 0 AND identity = @identity " +
                           "AND created_at > @since", ("@identity", identity), ("@since", since))).Count;

    /// <summary>The payments made for an invoice, oldest first</summary>
    public Task<List<CardPayment>> ForInvoiceAsync(long invoiceId) =>
        SelectAsync(" WHERE invoice_id = @invoice ORDER BY id", ("@invoice", invoiceId));

    /// <summary>
    /// Payments Mollie has not settled yet, made before the time given: the worker asks after them. A card saved with a
    /// $0 payment is done once authorized, which it may stay
    /// </summary>
    public Task<List<CardPayment>> InFlightAsync(long before) =>
        SelectAsync(" WHERE mollie_id IS NOT NULL AND session_id IS NULL AND status IN ('open', 'pending', 'authorized') " +
                    "AND applied_at IS NULL AND created_at < @before ORDER BY id", ("@before", before));

    /// <summary>Every payment the identity made, newest first, for its admin page</summary>
    public Task<List<CardPayment>> OfIdentityAsync(string identity) =>
        SelectAsync(" WHERE identity = @identity ORDER BY id DESC", ("@identity", identity));

    /// <summary>Renewal charges to saved cards that failed or Mollie refused, made since the time given</summary>
    public async Task<long> FailedRenewalsSinceAsync(long since)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM card_payments WHERE kind = 'invoice' AND saved_card = 1 AND created_at > @since " +
            $"AND status IN ({string.Join(", ", CardPayment.FailedStatuses.Select(f => $"'{f}'"))});";
        command.Parameters.AddWithValue("@since", since);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Notes a payment that needs a person; one already noted for this Mollie payment stays as it is</summary>
    public Task AddAlertAsync(long paymentId, string mollieId, long amountCents, string reason, long now) =>
        ExecuteAsync("INSERT OR IGNORE INTO payment_alerts (payment_id, mollie_id, amount_cents, reason, created_at) " +
                     "VALUES (@payment, @mollie, @cents, @reason, @now);",
            ("@payment", paymentId), ("@mollie", mollieId), ("@cents", amountCents), ("@reason", reason), ("@now", now));

    /// <summary>Open alerts, oldest first, and the latest resolved ones, newest first</summary>
    public async Task<(List<PaymentAlert> Open, List<PaymentAlert> Resolved)> AlertsAsync(int resolved)
    {
        var alerts = await AlertsWhereAsync(
            " WHERE a.resolved_at IS NULL OR a.id IN (SELECT id FROM payment_alerts WHERE resolved_at IS NOT NULL " +
            "ORDER BY resolved_at DESC LIMIT @limit)", ("@limit", resolved));
        return (alerts.Where(a => a.ResolvedAt == null).OrderBy(a => a.Id).ToList(),
            alerts.Where(a => a.ResolvedAt != null).OrderByDescending(a => a.ResolvedAt).ToList());
    }

    public async Task<PaymentAlert?> AlertForAsync(string mollieId) =>
        (await AlertsWhereAsync(" WHERE a.mollie_id = @mollie", ("@mollie", mollieId))).FirstOrDefault();

    /// <summary>Marks an open alert resolved; false when there is no such open one</summary>
    public async Task<bool> ResolveAlertAsync(long id, string by, long now) =>
        await ExecuteAsync("UPDATE payment_alerts SET resolved_at = @now, resolved_by = @by WHERE id = @id AND resolved_at IS NULL;",
            ("@id", id), ("@by", by), ("@now", now)) == 1;

    /// <summary>
    /// Notes a refund about to be asked of Mollie, before it is: null when one for this Mollie payment was noted
    /// already (given, or still being asked)
    /// </summary>
    public async Task<CardRefund?> AddPendingRefundAsync(string molliePaymentId, string identity, long amountCents,
        string by, long now)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT OR IGNORE INTO card_refunds (mollie_payment_id, refund_id, identity, amount_cents, created_at, made_by) " +
            "VALUES (@payment, '', @identity, @cents, @now, @by) RETURNING " + RefundColumns + ";";
        command.Parameters.AddWithValue("@payment", molliePaymentId);
        command.Parameters.AddWithValue("@identity", identity);
        command.Parameters.AddWithValue("@cents", amountCents);
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@by", by);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadRefund(reader) : null;
    }

    /// <summary>
    /// A pending refund was given by Mollie, as re_ Id: noted, in one transaction with resolving the alert about its
    /// payment and marking a payment here that was paid but not applied as refunded, so it is never applied
    /// </summary>
    public async Task<CardRefund> CompleteRefundAsync(string molliePaymentId, string refundId, long now, string by)
    {
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@payment", molliePaymentId);
        command.Parameters.AddWithValue("@refund", refundId);
        command.Parameters.AddWithValue("@now", now);
        command.Parameters.AddWithValue("@by", by);
        command.CommandText =
            "UPDATE payment_alerts SET resolved_at = @now, resolved_by = @by WHERE mollie_id = @payment AND resolved_at IS NULL;" +
            $"UPDATE card_payments SET status = '{CardPayment.Refunded}' " +
            "WHERE mollie_id = @payment AND status = 'paid' AND applied_at IS NULL;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "UPDATE card_refunds SET refund_id = @refund WHERE mollie_payment_id = @payment RETURNING " +
                              RefundColumns + ";";
        CardRefund refund;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            refund = ReadRefund(reader);
        }
        await transaction.CommitAsync();
        return refund;
    }

    /// <summary>Forgets a pending refund Mollie refused, so it can be asked again</summary>
    public Task DropPendingRefundAsync(string molliePaymentId) =>
        ExecuteAsync("DELETE FROM card_refunds WHERE mollie_payment_id = @payment AND refund_id = '';",
            ("@payment", molliePaymentId));

    /// <summary>The refund given for one of Mollie's payments; null when none was</summary>
    public async Task<CardRefund?> RefundForAsync(string molliePaymentId) =>
        (await RefundsWhereAsync(" WHERE mollie_payment_id = @payment", ("@payment", molliePaymentId))).FirstOrDefault();

    /// <summary>Refunds by Mollie payment Id: the identity's, or, with no identity, all made since the time given</summary>
    public async Task<Dictionary<string, CardRefund>> RefundsAsync(string? identity = null, long since = 0) =>
        (await RefundsWhereAsync(" WHERE (@identity IS NULL OR identity = @identity) AND created_at >= @since",
            ("@identity", identity), ("@since", since)))
        .ToDictionary(r => r.MolliePaymentId);

    public Task SetMollieIdAsync(long id, string mollieId, string status) =>
        UpdateAsync(id, "problem = CASE WHEN mollie_id IS @mollie THEN problem END, mollie_id = @mollie, status = @status", ("@mollie", mollieId), ("@status", status));

    public Task SetSessionIdAsync(long id, string sessionId) =>
        UpdateAsync(id, "session_id = @session", ("@session", sessionId));

    public Task SetStatusAsync(long id, string status, string? problem) =>
        UpdateAsync(id, "status = @status, problem = COALESCE(@problem, problem)", ("@status", status),
            ("@problem", problem));

    /// <summary>Marks a payment applied; an alert that its Mollie payment was paid but not applied is resolved</summary>
    public async Task MarkAppliedAsync(long id, long? subscriptionId, long now)
    {
        await UpdateAsync(id, "applied_at = @now, subscription_id = @subscription", ("@now", now),
            ("@subscription", subscriptionId));
        await ExecuteAsync("UPDATE payment_alerts SET resolved_at = @now, resolved_by = 'applied' " +
                           "WHERE payment_id = @id AND resolved_at IS NULL " +
                           "AND mollie_id = (SELECT mollie_id FROM card_payments WHERE id = @id);",
            ("@id", id), ("@now", now));
    }

    //

    private const string Select =
        """
        SELECT id, mollie_id, kind, identity, plan_id, term_months, amount_cents, invoice_id, host, status, created_at,
               applied_at, subscription_id, problem, session_id, customer_id, saved_card, made_by, submitted_at,
               stuck_at
        FROM card_payments
        """;

    private async Task<List<CardPayment>> SelectAsync(string where, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = Select + where + ";";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<CardPayment>();
        while (await reader.ReadAsync())
        {
            list.Add(new CardPayment(reader.GetInt64(0), reader.GetStringOrNull(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64OrNull(7), reader.GetStringOrNull(8), reader.GetString(9),
                reader.GetInt64(10), reader.GetInt64OrNull(11), reader.GetInt64OrNull(12), reader.GetStringOrNull(13),
                reader.GetStringOrNull(14), reader.GetStringOrNull(15), reader.GetInt64(16) == 1, reader.GetStringOrNull(17),
                reader.GetInt64OrNull(18), reader.GetInt64OrNull(19)));
        }
        return list;
    }

    private const string RefundColumns = "id, mollie_payment_id, refund_id, identity, amount_cents, created_at, made_by";

    private static CardRefund ReadRefund(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
            reader.GetInt64(5), reader.GetString(6));

    private async Task<List<CardRefund>> RefundsWhereAsync(string where, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RefundColumns} FROM card_refunds{where};";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<CardRefund>();
        while (await reader.ReadAsync())
        {
            list.Add(ReadRefund(reader));
        }
        return list;
    }

    // The identity is the payment's; whether it was refunded, from the refunds
    private async Task<List<PaymentAlert>> AlertsWhereAsync(string where, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT a.id, a.payment_id, COALESCE(p.identity, ''), a.mollie_id, a.amount_cents, a.reason, a.created_at, " +
            "a.resolved_at, a.resolved_by, " +
            "EXISTS (SELECT 1 FROM card_refunds r WHERE r.mollie_payment_id = a.mollie_id AND r.refund_id <> '') " +
            "FROM payment_alerts a LEFT JOIN card_payments p ON p.id = a.payment_id" + where + ";";
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<PaymentAlert>();
        while (await reader.ReadAsync())
        {
            list.Add(new PaymentAlert(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetString(5), reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt64(9) == 1));
        }
        return list;
    }

    // The rows it changed
    private async Task<int> ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return await command.ExecuteNonQueryAsync();
    }

    private Task UpdateAsync(long id, string set, params (string Name, object? Value)[] parameters) =>
        ExecuteAsync($"UPDATE card_payments SET {set} WHERE id = @id;", [("@id", id), .. parameters]);

    private async Task<SqliteConnection> OpenAsync()
    {
        if (!_initialized)
        {
            await _initializeLock.WaitAsync();
            try
            {
                if (!_initialized)
                {
                    var directory = Path.GetDirectoryName(_databasePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    await using var setup = new SqliteConnection(_connectionString);
                    await setup.OpenAsync();
                    await using var command = setup.CreateCommand();
                    command.CommandText =
                        """
                        PRAGMA journal_mode=WAL;
                        CREATE TABLE IF NOT EXISTS mollie_customers (
                            identity TEXT PRIMARY KEY,
                            customer_id TEXT NOT NULL,
                            created_at INTEGER NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS card_payments (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            mollie_id TEXT NULL UNIQUE,
                            kind TEXT NOT NULL,
                            identity TEXT NOT NULL,
                            plan_id TEXT NOT NULL,
                            term_months INTEGER NOT NULL,
                            amount_cents INTEGER NOT NULL,
                            invoice_id INTEGER NULL,
                            host TEXT NULL,
                            status TEXT NOT NULL,
                            created_at INTEGER NOT NULL,
                            applied_at INTEGER NULL,
                            subscription_id INTEGER NULL,
                            problem TEXT NULL,
                            session_id TEXT NULL,
                            customer_id TEXT NULL,
                            saved_card INTEGER NOT NULL DEFAULT 0,
                            made_by TEXT NULL,
                            submitted_at INTEGER NULL,
                            stuck_at INTEGER NULL
                        );
                        CREATE INDEX IF NOT EXISTS ix_card_payments_invoice ON card_payments(invoice_id);
                        CREATE INDEX IF NOT EXISTS ix_card_payments_status ON card_payments(status);
                        CREATE INDEX IF NOT EXISTS ix_card_payments_identity ON card_payments(identity);
                        CREATE TABLE IF NOT EXISTS payment_alerts (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            payment_id INTEGER NOT NULL,
                            mollie_id TEXT NOT NULL UNIQUE,
                            amount_cents INTEGER NOT NULL,
                            reason TEXT NOT NULL,
                            created_at INTEGER NOT NULL,
                            resolved_at INTEGER NULL,
                            resolved_by TEXT NULL
                        );
                        CREATE TABLE IF NOT EXISTS card_refunds (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            mollie_payment_id TEXT NOT NULL UNIQUE,
                            refund_id TEXT NOT NULL,
                            identity TEXT NOT NULL,
                            amount_cents INTEGER NOT NULL,
                            created_at INTEGER NOT NULL,
                            made_by TEXT NOT NULL
                        );
                        CREATE TABLE IF NOT EXISTS saved_cards (
                            identity TEXT PRIMARY KEY,
                            customer_id TEXT NOT NULL,
                            mandate_id TEXT NULL,
                            label TEXT NULL,
                            last_digits TEXT NULL,
                            expires TEXT NULL,
                            how TEXT NULL,
                            test_mode INTEGER NOT NULL,
                            updated_at INTEGER NOT NULL,
                            removed_at INTEGER NULL
                        );
                        """;
                    await command.ExecuteNonQueryAsync();

                    // Databases from before checkout sessions, and before the customer and saved card were kept
                    foreach (var (column, type) in new[]
                             {
                                 ("session_id", "TEXT NULL"), ("customer_id", "TEXT NULL"),
                                 ("saved_card", "INTEGER NOT NULL DEFAULT 0"), ("made_by", "TEXT NULL"),
                                 ("submitted_at", "INTEGER NULL"), ("stuck_at", "INTEGER NULL"),
                             })
                    {
                        if (await Sqlite.AddColumnIfMissingAsync(setup, "card_payments", column, type))
                        {
                            if (column == "saved_card")
                            {
                                // Until now every invoice payment was the worker charging the saved card
                                command.CommandText = "UPDATE card_payments SET saved_card = 1 WHERE kind = 'invoice';";
                                await command.ExecuteNonQueryAsync();
                            }
                        }
                    }
                    // After the columns above: the worker's look at checkout sessions not yet settled
                    command.CommandText = "CREATE INDEX IF NOT EXISTS ix_card_payments_open_sessions ON card_payments(created_at) " +
                                          "WHERE session_id IS NOT NULL AND applied_at IS NULL;";
                    await command.ExecuteNonQueryAsync();
                    _initialized = true;
                }
            }
            finally
            {
                _initializeLock.Release();
            }
        }

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }
}

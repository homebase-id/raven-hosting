using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>
/// A card payment asked of Mollie: buying a plan (<see cref="PaymentKind.Purchase"/>), or an invoice charged to the
/// card saved with the first one (<see cref="PaymentKind.Invoice"/>). Kept so a payment Mollie reports paid is applied
/// once, whether the payer's return, the webhook or the worker hears of it first.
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
    bool SavedCard = false)
{
    public PlanPrice Price => new(TermMonths, AmountCents);

    /// <summary>Mollie may still make it paid</summary>
    public bool IsInFlight => Status is "new" or "open" or "pending" or "authorized";
}

public static class PaymentKind
{
    public const string Purchase = "purchase";
    public const string Invoice = "invoice";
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
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
        }.ToString();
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
    // Payments
    //

    /// <summary>A payment about to be asked of Mollie, status <c>new</c></summary>
    public async Task<CardPayment> AddAsync(string kind, string identity, string planId, PlanPrice price, long? invoiceId,
        string? host, long now, string? customerId = null, bool savedCard = false)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO card_payments (kind, identity, plan_id, term_months, amount_cents, invoice_id, host, status,
                                       created_at, customer_id, saved_card)
            VALUES (@kind, @identity, @planId, @months, @cents, @invoice, @host, 'new', @now, @customer, @savedCard)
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
        return (await GetAsync((long)(await command.ExecuteScalarAsync())!))!;
    }

    public async Task<CardPayment?> GetAsync(long id) =>
        (await SelectAsync(" WHERE id = @id", ("@id", id))).FirstOrDefault();

    public async Task<CardPayment?> ByMollieIdAsync(string mollieId) =>
        (await SelectAsync(" WHERE mollie_id = @mollie", ("@mollie", mollieId))).FirstOrDefault();

    /// <summary>The identity's latest purchase of this at this price that is on a checkout session, not yet paid for</summary>
    public async Task<CardPayment?> UnusedSessionAsync(string identity, string planId, PlanPrice price) =>
        (await SelectAsync(" WHERE kind = 'purchase' AND session_id IS NOT NULL AND status = 'new' AND identity = @identity " +
                           "AND plan_id = @planId AND term_months = @months AND amount_cents = @cents ORDER BY id DESC LIMIT 1",
            ("@identity", identity), ("@planId", planId), ("@months", price.Months), ("@cents", price.AmountCents)))
        .FirstOrDefault();

    /// <summary>
    /// Purchases on a checkout session that may yet be paid, made between the times given: the worker asks after them. A
    /// failed one counts until its session expires, as the buyer can try another card on it.
    /// </summary>
    public Task<List<CardPayment>> OpenSessionsAsync(long after, long before) =>
        SelectAsync(" WHERE session_id IS NOT NULL AND applied_at IS NULL AND status NOT IN ('paid', 'expired', 'error') " +
                    "AND created_at > @after AND created_at < @before ORDER BY id", ("@after", after), ("@before", before));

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

    /// <summary>The payments made for an invoice, oldest first</summary>
    public Task<List<CardPayment>> ForInvoiceAsync(long invoiceId) =>
        SelectAsync(" WHERE invoice_id = @invoice ORDER BY id", ("@invoice", invoiceId));

    /// <summary>Payments Mollie has not settled yet, made before the time given: the worker asks after them</summary>
    public Task<List<CardPayment>> InFlightAsync(long before) =>
        SelectAsync(" WHERE mollie_id IS NOT NULL AND session_id IS NULL AND status IN ('open', 'pending', 'authorized') AND created_at < @before " +
                    "ORDER BY id", ("@before", before));

    /// <summary>Payments that were paid but could not be applied: someone must refund or apply them by hand</summary>
    public Task<List<CardPayment>> UnappliedPaidAsync() =>
        SelectAsync(" WHERE status = 'paid' AND applied_at IS NULL ORDER BY id");

    public Task SetMollieIdAsync(long id, string mollieId, string status) =>
        UpdateAsync(id, "mollie_id = @mollie, status = @status", ("@mollie", mollieId), ("@status", status));

    public Task SetSessionIdAsync(long id, string sessionId) =>
        UpdateAsync(id, "session_id = @session", ("@session", sessionId));

    public Task SetStatusAsync(long id, string status, string? problem) =>
        UpdateAsync(id, "status = @status, problem = COALESCE(@problem, problem)", ("@status", status),
            ("@problem", problem));

    public Task MarkAppliedAsync(long id, long? subscriptionId, long now) =>
        UpdateAsync(id, "applied_at = @now, subscription_id = @subscription", ("@now", now),
            ("@subscription", subscriptionId));

    //

    private const string Select =
        """
        SELECT id, mollie_id, kind, identity, plan_id, term_months, amount_cents, invoice_id, host, status, created_at,
               applied_at, subscription_id, problem, session_id, customer_id, saved_card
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
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            long? Number(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
            list.Add(new CardPayment(reader.GetInt64(0), Text(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetInt32(5), reader.GetInt64(6), Number(7), Text(8), reader.GetString(9),
                reader.GetInt64(10), Number(11), Number(12), Text(13),
                Text(14), Text(15), reader.GetInt64(16) == 1));
        }
        return list;
    }

    private async Task UpdateAsync(long id, string set, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE card_payments SET {set} WHERE id = @id;";
        command.Parameters.AddWithValue("@id", id);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        await command.ExecuteNonQueryAsync();
    }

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
                            saved_card INTEGER NOT NULL DEFAULT 0
                        );
                        CREATE INDEX IF NOT EXISTS ix_card_payments_invoice ON card_payments(invoice_id);
                        CREATE INDEX IF NOT EXISTS ix_card_payments_status ON card_payments(status);
                        """;
                    await command.ExecuteNonQueryAsync();

                    // Databases from before checkout sessions, and before the customer and saved card were kept
                    foreach (var (column, type) in new[]
                             {
                                 ("session_id", "TEXT NULL"), ("customer_id", "TEXT NULL"),
                                 ("saved_card", "INTEGER NOT NULL DEFAULT 0"),
                             })
                    {
                        command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('card_payments') WHERE name = '{column}';";
                        if ((long)(await command.ExecuteScalarAsync())! == 0)
                        {
                            command.CommandText = $"ALTER TABLE card_payments ADD COLUMN {column} {type};";
                            await command.ExecuteNonQueryAsync();
                            if (column == "saved_card")
                            {
                                // Until now every invoice payment was the worker charging the saved card
                                command.CommandText = "UPDATE card_payments SET saved_card = 1 WHERE kind = 'invoice';";
                                await command.ExecuteNonQueryAsync();
                            }
                        }
                    }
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

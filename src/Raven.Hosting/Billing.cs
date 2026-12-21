using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>The name and address an owner wants on their invoices; all optional, the identity is always printed</summary>
/// <param name="Address">As they typed it, lines and all</param>
/// <param name="TaxId">Their VAT or tax number, for a business</param>
/// <param name="Email">Where to reach them about their plan (receipts, reminders); nothing is sent to it yet</param>
public record BillingDetails(string Identity, string? Name, string? Company, string? Address, string? Country,
    string? TaxId, long UpdatedAt, string? Email = null)
{
    public const int NameMax = 200;
    public const int CompanyMax = 200;
    public const int AddressMax = 500;
    public const int CountryMax = 100;
    public const int TaxIdMax = 100;
    public const int EmailMax = 254;

    /// <summary>What the email field says it is for: nothing is sent to it yet, so no more than this</summary>
    public const string EmailHint = "We'll use it for receipts and reminders about your plan. We don't share it.";

    /// <summary>Whether what was typed is one email address, with a domain</summary>
    public static bool IsEmail(string value) =>
        value.Length <= EmailMax && System.Net.Mail.MailAddress.TryCreate(value, out var address) &&
        address.Address == value && address.Host.Contains('.');

    public static BillingDetails None(string identity) => new(identity, null, null, null, null, null, 0);

    /// <summary>
    /// As the billing form sends them: trimmed, cut to length, empty ones none. An email that is not one is left out,
    /// and EmailRefused says so, so the rest is still saved
    /// </summary>
    public static (BillingDetails Details, bool EmailRefused) FromForm(string identity, IFormCollection form, long now,
        string? emailBefore)
    {
        string? Field(string name, int most) =>
            ((string?)form[name])?.Replace("\r", "").Trim() is { Length: > 0 } value ? value[..Math.Min(value.Length, most)] : null;
        var email = ((string?)form["email"])?.Trim() is { Length: > 0 } typed ? typed : null;
        var refused = email != null && !IsEmail(email);
        return (new BillingDetails(identity, Field("name", NameMax), Field("company", CompanyMax),
            Field("address", AddressMax), Field("country", CountryMax), Field("taxId", TaxIdMax), now,
            refused ? emailBefore : email), refused);
    }

}

/// <summary>An invoice as its page shows it: the invoice, and what it was for</summary>
/// <param name="Number">What it is called, like RH-000042</param>
public record InvoiceView(Invoice Invoice, string Number, string PlanName, int Seats, BillingDetails Buyer)
{
    /// <summary>The amount in full, like "$5.00 USD"</summary>
    public string Amount => Money.Exact(Invoice.AmountCents) + " USD";

    public static string NumberOf(long id) => $"RH-{id:D6}";
}

/// <summary>Owners' billing details, in the same SQLite file as the rest</summary>
/// <summary>How saving the billing form went</summary>
public enum BillingSaved
{
    Saved,
    NotAnEmail,
    EmailNeeded,
}

public class BillingStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;

    public BillingStore(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = Sqlite.ConnectionString(databasePath);
    }

    /// <summary>
    /// Saves the billing form for the identity: from Billing, where a paid plan needs an email, or an admin, where it
    /// may be left empty. An email that is not one, or one left out that is needed, keeps the one before; the rest is
    /// saved either way.
    /// </summary>
    public async Task<BillingSaved> SaveFormAsync(string identity, IFormCollection form, long now, bool needsEmail)
    {
        var before = await ForAsync(identity);
        var (details, emailRefused) = BillingDetails.FromForm(identity, form, now, before.Email);
        if (needsEmail && details.Email == null)
        {
            await SetAsync(details with { Email = before.Email });
            return BillingSaved.EmailNeeded;
        }
        await SetAsync(details);
        return emailRefused ? BillingSaved.NotAnEmail : BillingSaved.Saved;
    }

    /// <summary>
    /// The email a paid plan's receipts go to: the one saved, or else the one typed, saved now if it is one. False when
    /// there is none that is an email
    /// </summary>
    public async Task<bool> HasEmailAsync(string identity, string? typed, long now)
    {
        var details = await ForAsync(identity);
        if (details.Email != null)
        {
            return true;
        }
        if (typed?.Trim() is not { Length: > 0 } email || !BillingDetails.IsEmail(email))
        {
            return false;
        }
        await SetAsync(details with { Email = email, UpdatedAt = now });
        return true;
    }

    /// <summary>Theirs, or none filled in</summary>
    public async Task<BillingDetails> ForAsync(string identity)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name, company, address, country, tax_id, updated_at, email FROM billing_details WHERE identity = @identity;";
        command.Parameters.AddWithValue("@identity", identity);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return BillingDetails.None(identity);
        }
        return new BillingDetails(identity, reader.GetStringOrNull(0), reader.GetStringOrNull(1), reader.GetStringOrNull(2), reader.GetStringOrNull(3), reader.GetStringOrNull(4), reader.GetInt64(5), reader.GetStringOrNull(6));
    }

    public async Task SetAsync(BillingDetails details)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO billing_details (identity, name, company, address, country, tax_id, email, updated_at)
            VALUES (@identity, @name, @company, @address, @country, @taxId, @email, @now)
            ON CONFLICT(identity) DO UPDATE SET name = excluded.name, company = excluded.company,
                address = excluded.address, country = excluded.country, tax_id = excluded.tax_id,
                email = excluded.email, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("@identity", details.Identity);
        command.Parameters.AddWithValue("@name", (object?)details.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("@company", (object?)details.Company ?? DBNull.Value);
        command.Parameters.AddWithValue("@address", (object?)details.Address ?? DBNull.Value);
        command.Parameters.AddWithValue("@country", (object?)details.Country ?? DBNull.Value);
        command.Parameters.AddWithValue("@taxId", (object?)details.TaxId ?? DBNull.Value);
        command.Parameters.AddWithValue("@email", (object?)details.Email ?? DBNull.Value);
        command.Parameters.AddWithValue("@now", details.UpdatedAt);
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
                        CREATE TABLE IF NOT EXISTS billing_details (
                            identity TEXT PRIMARY KEY,
                            name TEXT NULL,
                            company TEXT NULL,
                            address TEXT NULL,
                            country TEXT NULL,
                            tax_id TEXT NULL,
                            updated_at INTEGER NOT NULL
                        );
                        """;
                    await command.ExecuteNonQueryAsync();
                    // Added after the table was first made
                    await Sqlite.AddColumnIfMissingAsync(setup, "billing_details", "email", "TEXT NULL");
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

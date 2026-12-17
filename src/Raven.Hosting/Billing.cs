using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>
/// Who issues the invoices, at the top of each (RavenHosting__Billing__*). Only what is configured is printed; with
/// nothing, the invoice names only <see cref="UpgradeOptions.DisplayName"/>.
/// </summary>
/// <param name="Address">Its lines; configured with | between them</param>
/// <param name="Note">A line under the total, like how tax is handled</param>
public record SellerDetails(string Name, IReadOnlyList<string> Address, string? TaxId, string? Email, string? Note)
{
    public static SellerDetails FromConfiguration(IConfiguration configuration, UpgradeOptions site)
    {
        string? Text(string key) => configuration[$"RavenHosting:Billing:{key}"] is { } value && value.Trim() != ""
            ? value.Trim()
            : null;
        return new SellerDetails(Text("Name") ?? site.DisplayName,
            Text("Address")?.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [],
            Text("TaxId"), Text("Email"), Text("Note"));
    }
}

/// <summary>The name and address an owner wants on their invoices; all optional, the identity is always printed</summary>
/// <param name="Address">As they typed it, lines and all</param>
/// <param name="TaxId">Their VAT or tax number, for a business</param>
public record BillingDetails(string Identity, string? Name, string? Company, string? Address, string? Country,
    string? TaxId, long UpdatedAt)
{
    public static BillingDetails None(string identity) => new(identity, null, null, null, null, null, 0);

    public bool IsEmpty => Name == null && Company == null && Address == null && Country == null && TaxId == null;
}

/// <summary>An invoice as its page shows it: the invoice, and what it was for</summary>
/// <param name="Number">What it is called, like RH-000042</param>
public record InvoiceView(Invoice Invoice, string Number, string PlanName, int Seats, BillingDetails Buyer)
{
    /// <summary>The amount in full, like "$5.00 USD"</summary>
    public string Amount => "$" + (Invoice.AmountCents / 100m).ToString("N2", CultureInfo.InvariantCulture) + " USD";

    public static string NumberOf(long id) => $"RH-{id:D6}";
}

/// <summary>Owners' billing details, in the same SQLite file as the rest</summary>
public class BillingStore
{
    private readonly string _connectionString;
    private readonly string _databasePath;
    private readonly SemaphoreSlim _initializeLock = new(1, 1);
    private bool _initialized;

    public BillingStore(string databasePath)
    {
        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 30,
        }.ToString();
    }

    /// <summary>Theirs, or none filled in</summary>
    public async Task<BillingDetails> ForAsync(string identity)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name, company, address, country, tax_id, updated_at FROM billing_details WHERE identity = @identity;";
        command.Parameters.AddWithValue("@identity", identity);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return BillingDetails.None(identity);
        }
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new BillingDetails(identity, Text(0), Text(1), Text(2), Text(3), Text(4), reader.GetInt64(5));
    }

    public async Task SetAsync(BillingDetails details)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO billing_details (identity, name, company, address, country, tax_id, updated_at)
            VALUES (@identity, @name, @company, @address, @country, @taxId, @now)
            ON CONFLICT(identity) DO UPDATE SET name = excluded.name, company = excluded.company,
                address = excluded.address, country = excluded.country, tax_id = excluded.tax_id,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("@identity", details.Identity);
        command.Parameters.AddWithValue("@name", (object?)details.Name ?? DBNull.Value);
        command.Parameters.AddWithValue("@company", (object?)details.Company ?? DBNull.Value);
        command.Parameters.AddWithValue("@address", (object?)details.Address ?? DBNull.Value);
        command.Parameters.AddWithValue("@country", (object?)details.Country ?? DBNull.Value);
        command.Parameters.AddWithValue("@taxId", (object?)details.TaxId ?? DBNull.Value);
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

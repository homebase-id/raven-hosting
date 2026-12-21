using Microsoft.Data.Sqlite;

namespace Raven.Hosting;

/// <summary>What every store does with its SQLite file the same way</summary>
public static class Sqlite
{
    /// <summary>The file, made when missing, waiting up to 30 seconds for another writer</summary>
    public static string ConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        DefaultTimeout = 30,
    }.ToString();

    /// <summary>Adds a column a table was made without, for databases from before it; true when it was added</summary>
    public static async Task<bool> AddColumnIfMissingAsync(SqliteConnection connection, string table, string column,
        string definition)
    {
        await using var columns = connection.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info(@table) WHERE name = @column;";
        columns.Parameters.AddWithValue("@table", table);
        columns.Parameters.AddWithValue("@column", column);
        if (Convert.ToInt64(await columns.ExecuteScalarAsync()) != 0)
        {
            return false;
        }
        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync();
        return true;
    }

    /// <summary>A text column, null as null</summary>
    public static string? GetStringOrNull(this SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    /// <summary>A number column, null as null</summary>
    public static long? GetInt64OrNull(this SqliteDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
}

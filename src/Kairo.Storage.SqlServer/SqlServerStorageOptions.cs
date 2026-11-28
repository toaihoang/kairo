using System.Text.RegularExpressions;

namespace Kairo.Storage.SqlServer;

/// <summary>Settings of the SQL Server storage.</summary>
public sealed partial class SqlServerStorageOptions
{
    /// <summary>The schema used unless <see cref="Schema"/> is set: "kairo".</summary>
    public const string DefaultSchema = "kairo";

    /// <summary>The longest schema name SQL Server allows.</summary>
    public const int MaxSchemaLength = 128;

    /// <summary>The connection string of the database that holds Kairo's tables.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// The schema that holds Kairo's tables: letters, digits and underscores, starting with a letter or
    /// underscore, at most <see cref="MaxSchemaLength"/> characters.
    /// </summary>
    public string Schema { get; set; } = DefaultSchema;

    /// <summary>
    /// Creates and upgrades the tables on first use. Turn it off when a DBA runs the script from
    /// <see cref="KairoSqlServer.GenerateMigrationScript"/>; the storage then only checks the schema
    /// version on first use, and fails with a clear error when the script was not run.
    /// </summary>
    public bool AutoMigrate { get; set; } = true;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new ArgumentException("Set the ConnectionString of the SQL Server storage.");
        }

        ValidateSchema(Schema);
    }

    /// <summary>The schema name is written into SQL text, so only plain identifiers are allowed.</summary>
    internal static void ValidateSchema(string schema)
    {
        if (schema is null || !SchemaNamePattern().IsMatch(schema))
        {
            throw new ArgumentException($"Schema '{schema}' is not valid. Use at most {MaxSchemaLength} letters, digits and underscores, starting with a letter or underscore.");
        }
    }

    // 1 + 127 = MaxSchemaLength characters.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex SchemaNamePattern();
}

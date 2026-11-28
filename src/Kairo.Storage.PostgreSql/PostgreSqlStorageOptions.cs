using System.Text.RegularExpressions;
using Npgsql;

namespace Kairo.Storage.PostgreSql;

/// <summary>Settings of the PostgreSQL storage.</summary>
public sealed partial class PostgreSqlStorageOptions
{
    /// <summary>The schema used unless <see cref="Schema"/> is set: "kairo".</summary>
    public const string DefaultSchema = "kairo";

    /// <summary>
    /// The NOTIFY channel is "kairo_" + the schema, and PostgreSQL rejects channel names longer than
    /// 63 characters, so the schema is limited to 63 - 6 = 57 characters.
    /// </summary>
    public const int MaxSchemaLength = 57;

    /// <summary>The connection string. Ignored when <see cref="DataSource"/> is set.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>A data source owned by the app. Kairo uses it but does not dispose it.</summary>
    public NpgsqlDataSource? DataSource { get; set; }

    /// <summary>
    /// The schema that holds Kairo's tables: lowercase letters, digits and underscores, at most
    /// <see cref="MaxSchemaLength"/> characters.
    /// </summary>
    public string Schema { get; set; } = DefaultSchema;

    /// <summary>
    /// Creates and upgrades the tables on first use. Turn it off when a DBA runs the script from
    /// <see cref="KairoPostgreSql.GenerateMigrationScript"/>; the storage then only checks the schema
    /// version on first use, and fails with a clear error when the script was not run.
    /// </summary>
    public bool AutoMigrate { get; set; } = true;

    /// <summary>Wakes workers with LISTEN/NOTIFY when another process enqueues a job, instead of waiting for the poll.</summary>
    public bool UseNotifications { get; set; } = true;

    internal void Validate()
    {
        if (DataSource is null && string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new ArgumentException("Set either ConnectionString or DataSource for the PostgreSQL storage.");
        }

        ValidateSchema(Schema);
    }

    /// <summary>The schema name is written into SQL text, so only plain identifiers are allowed.</summary>
    internal static void ValidateSchema(string schema)
    {
        if (schema is null || !SchemaNamePattern().IsMatch(schema))
        {
            throw new ArgumentException($"Schema '{schema}' is not valid. Use at most {MaxSchemaLength} lowercase letters, digits and underscores, starting with a letter or underscore.");
        }
    }

    // 1 + 56 = MaxSchemaLength characters.
    [GeneratedRegex("^[a-z_][a-z0-9_]{0,56}$")]
    private static partial Regex SchemaNamePattern();
}

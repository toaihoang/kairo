using System.Globalization;
using System.Reflection;
using System.Text;
using Npgsql;

namespace Kairo.Storage.PostgreSql;

/// <summary>
/// Creates and upgrades Kairo's tables from the SQL scripts embedded in this assembly
/// (Migrations/NNNN_description.sql). Each script runs once; the applied versions are stored
/// in {schema}.schema_versions.
/// </summary>
/// <remarks>
/// Everything runs in one transaction under an advisory lock, so servers that start at the same
/// time wait for each other instead of running the same script twice. PostgreSQL DDL is
/// transactional, so a failed script leaves no half-created tables.
/// </remarks>
internal static class PostgreSqlMigrator
{
    private const string ResourcePrefix = "Kairo.Storage.PostgreSql.Migrations.";
    private const string SchemaPlaceholder = "{schema}";

    public static async Task MigrateAsync(NpgsqlDataSource dataSource, string schema, CancellationToken cancellationToken)
    {
        List<Migration> migrations = LoadMigrations();

        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await AcquireMigrationLockAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, CreateSchemaSql(schema), cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, CreateVersionsTableSql(schema), cancellationToken).ConfigureAwait(false);

        int currentVersion = await GetCurrentVersionAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        foreach (Migration migration in migrations)
        {
            if (migration.Version <= currentVersion)
            {
                continue;
            }

            string script = migration.Script.Replace(SchemaPlaceholder, schema, StringComparison.Ordinal);
            await ExecuteAsync(connection, transaction, script, cancellationToken).ConfigureAwait(false);
            await RecordVersionAsync(connection, transaction, schema, migration.Version, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The newest schema version this assembly knows.</summary>
    public static int LatestVersion
    {
        get
        {
            List<Migration> migrations = LoadMigrations();
            return migrations[migrations.Count - 1].Version;
        }
    }

    /// <summary>
    /// The migrations after <paramref name="fromVersion"/> as one script for a DBA, in one transaction unless
    /// <paramref name="inTransaction"/> is false. Running it twice fails on the version insert and rolls back,
    /// so it changes nothing.
    /// </summary>
    public static string GenerateScript(string schema, int fromVersion, bool inTransaction)
    {
        List<Migration> migrations = LoadMigrations();
        StringBuilder script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $"-- Kairo PostgreSQL schema \"{schema}\", migrations after version {fromVersion}.").AppendLine();
        if (inTransaction)
        {
            script.AppendLine("begin;");
        }

        script.AppendLine();
        script.Append(CreateSchemaSql(schema)).AppendLine(";");
        script.Append(CreateVersionsTableSql(schema)).AppendLine(";");

        foreach (Migration migration in migrations)
        {
            if (migration.Version <= fromVersion)
            {
                continue;
            }

            script.AppendLine();
            script.Append("-- ").AppendLine(migration.FileName);
            script.AppendLine(migration.Script.Replace(SchemaPlaceholder, schema, StringComparison.Ordinal).TrimEnd());
            script.Append(CultureInfo.InvariantCulture, $"insert into {schema}.schema_versions (version, applied_at) values ({migration.Version}, now());").AppendLine();
        }

        if (inTransaction)
        {
            script.AppendLine();
            script.AppendLine("commit;");
        }

        return script.ToString();
    }

    /// <summary>
    /// Returns the version stored in the schema, or 0 when the schema or the version table does not exist.
    /// </summary>
    public static async Task<int> GetCurrentVersionAsync(NpgsqlDataSource dataSource, string schema, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await GetCurrentVersionAsync(connection, transaction: null, schema, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable || ex.SqlState == PostgresErrorCodes.InvalidSchemaName)
        {
            return 0;
        }
    }

    /// <summary>The embedded scripts, sorted by version.</summary>
    internal static List<Migration> LoadMigrations()
    {
        Assembly assembly = typeof(PostgreSqlMigrator).Assembly;
        List<Migration> migrations = new List<Migration>();

        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string fileName = resourceName.Substring(ResourcePrefix.Length);
            int version = ParseVersion(fileName);
            string script = ReadResource(assembly, resourceName);
            migrations.Add(new Migration(version, fileName, script));
        }

        migrations.Sort(CompareByVersion);
        return migrations;
    }

    /// <summary>Reads the number before the first underscore: "0001_initial.sql" is version 1.</summary>
    private static int ParseVersion(string fileName)
    {
        int underscore = fileName.IndexOf('_', StringComparison.Ordinal);
        if (underscore <= 0)
        {
            throw new InvalidOperationException($"Migration '{fileName}' must be named NNNN_description.sql.");
        }

        return int.Parse(fileName.AsSpan(0, underscore), NumberStyles.None, CultureInfo.InvariantCulture);
    }

    private static string ReadResource(Assembly assembly, string resourceName)
    {
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"Embedded migration '{resourceName}' was not found.");
        }

        using StreamReader reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static int CompareByVersion(Migration first, Migration second)
    {
        return first.Version.CompareTo(second.Version);
    }

    private static string CreateSchemaSql(string schema)
    {
        return "create schema if not exists " + schema;
    }

    private static string CreateVersionsTableSql(string schema)
    {
        return "create table if not exists " + schema + ".schema_versions (version integer not null primary key, applied_at timestamptz not null)";
    }

    private static async Task<int> GetCurrentVersionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string schema, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new NpgsqlCommand("select coalesce(max(version), 0) from " + schema + ".schema_versions", connection, transaction);
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task RecordVersionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, int version, CancellationToken cancellationToken)
    {
        string sql = "insert into " + schema + ".schema_versions (version, applied_at) values (@version, now())";
        await using NpgsqlCommand command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<int>("version", version));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until no other server migrates this schema; the lock is released when the transaction ends.</summary>
    private static async Task AcquireMigrationLockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
        string sql = "select pg_advisory_xact_lock(hashtext('kairo.migrations.' || @schema))";
        await using NpgsqlCommand command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<string>("schema", schema));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal sealed record Migration(int Version, string FileName, string Script);
}

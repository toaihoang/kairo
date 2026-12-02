using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Kairo.Storage.SqlServer;

/// <summary>
/// Creates and upgrades Kairo's tables from the SQL scripts embedded in this assembly
/// (Migrations/NNNN_description.sql, one batch each, without GO). Each script runs once; the applied
/// versions are stored in [{schema}].[schema_versions].
/// </summary>
/// <remarks>
/// Everything runs in one transaction under an application lock (sp_getapplock), so servers that start
/// at the same time wait for each other instead of running the same script twice. A failed script rolls
/// back with the transaction.
/// </remarks>
internal static class SqlServerMigrator
{
    private const string ResourcePrefix = "Kairo.Storage.SqlServer.Migrations.";
    private const string SchemaPlaceholder = "{schema}";

    // Invalid object name: the version table, or the schema itself, does not exist yet.
    private const int InvalidObjectNameError = 208;

    /// <summary>The newest schema version this assembly knows.</summary>
    public static int LatestVersion
    {
        get
        {
            List<Migration> migrations = LoadMigrations();
            return migrations[migrations.Count - 1].Version;
        }
    }

    public static async Task MigrateAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        List<Migration> migrations = LoadMigrations();

        await using SqlConnection connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await AcquireMigrationLockAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, CreateSchemaSql(schema), cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, CreateVersionsTableSql(schema), cancellationToken).ConfigureAwait(false);

        int currentVersion = await ReadVersionAsync(connection, transaction, schema, cancellationToken).ConfigureAwait(false);
        foreach (Migration migration in migrations)
        {
            if (migration.Version <= currentVersion)
            {
                continue;
            }

            string script = migration.Script.Replace(SchemaPlaceholder, schema, StringComparison.Ordinal);
            await ExecuteAsync(connection, transaction, script, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, RecordVersionSql(schema, migration.Version), cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns the version stored in the schema, or 0 when the schema or the version table does not exist.</summary>
    public static async Task<int> GetCurrentVersionAsync(string connectionString, string schema, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadVersionAsync(connection, transaction: null, schema, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number == InvalidObjectNameError)
        {
            return 0;
        }
    }

    /// <summary>
    /// The migrations after <paramref name="fromVersion"/> as one script for a DBA: a single batch in one
    /// transaction (unless <paramref name="inTransaction"/> is false), with XACT_ABORT on, so any error rolls
    /// everything back. Running it twice fails on the version insert and changes nothing.
    /// <paramref name="toVersion"/> stops at an older version, for the tests of upgrades.
    /// </summary>
    public static string GenerateScript(string schema, int fromVersion, bool inTransaction, int toVersion = int.MaxValue)
    {
        List<Migration> migrations = LoadMigrations();
        StringBuilder script = new StringBuilder();
        script.Append(CultureInfo.InvariantCulture, $"-- Kairo SQL Server schema [{schema}], migrations after version {fromVersion}. One batch: run it as a whole.").AppendLine();
        if (inTransaction)
        {
            script.AppendLine("set xact_abort on;");
            script.AppendLine("begin transaction;");
        }

        script.AppendLine();
        script.Append(CreateSchemaSql(schema)).AppendLine(";");
        script.Append(CreateVersionsTableSql(schema)).AppendLine(";");

        foreach (Migration migration in migrations)
        {
            if (migration.Version <= fromVersion || migration.Version > toVersion)
            {
                continue;
            }

            script.AppendLine();
            script.Append("-- ").AppendLine(migration.FileName);
            script.AppendLine(migration.Script.Replace(SchemaPlaceholder, schema, StringComparison.Ordinal).TrimEnd());
            script.Append(RecordVersionSql(schema, migration.Version)).AppendLine(";");
        }

        if (inTransaction)
        {
            script.AppendLine();
            script.AppendLine("commit transaction;");
        }

        return script.ToString();
    }

    /// <summary>The embedded scripts, sorted by version.</summary>
    internal static List<Migration> LoadMigrations()
    {
        Assembly assembly = typeof(SqlServerMigrator).Assembly;
        List<Migration> migrations = new List<Migration>();

        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string fileName = resourceName.Substring(ResourcePrefix.Length);
            migrations.Add(new Migration(ParseVersion(fileName), fileName, ReadResource(assembly, resourceName)));
        }

        migrations.Sort(CompareByVersion);
        return migrations;
    }

    // CREATE SCHEMA must be alone in its batch, so it runs through EXEC.
    private static string CreateSchemaSql(string schema)
    {
        return $"if schema_id(N'{schema}') is null exec(N'create schema [{schema}]')";
    }

    private static string CreateVersionsTableSql(string schema)
    {
        return $"if object_id(N'[{schema}].[schema_versions]', N'U') is null create table [{schema}].[schema_versions] (version int not null primary key, applied_at datetimeoffset(7) not null)";
    }

    private static string RecordVersionSql(string schema, int version)
    {
        return string.Create(CultureInfo.InvariantCulture, $"insert into [{schema}].[schema_versions] (version, applied_at) values ({version}, sysdatetimeoffset())");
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

    private static async Task<int> ReadVersionAsync(SqlConnection connection, SqlTransaction? transaction, string schema, CancellationToken cancellationToken)
    {
        await using SqlCommand command = new SqlCommand($"select coalesce(max(version), 0) from [{schema}].[schema_versions]", connection, transaction);
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <summary>Waits until no other server migrates this schema; the lock is released when the transaction ends.</summary>
    private static async Task AcquireMigrationLockAsync(SqlConnection connection, SqlTransaction transaction, string schema, CancellationToken cancellationToken)
    {
        const string Sql = "exec sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1";
        await using SqlCommand command = new SqlCommand(Sql, connection, transaction);
        SqlServerParameters.AddText(command, "resource", "kairo.migrations." + schema);

        // Waiting for another server's migration can take longer than the default command timeout.
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using SqlCommand command = new SqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal sealed record Migration(int Version, string FileName, string Script);
}

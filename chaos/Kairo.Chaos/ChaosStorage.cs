using Kairo.Storage;
using Kairo.Storage.PostgreSql;
using Kairo.Storage.Redis;
using Kairo.Storage.SqlServer;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Kairo.Chaos;

/// <summary>
/// The storages that several servers can share. The JSON file storage supports one server only, and the
/// in-memory storage lives in one process, so neither takes part.
/// </summary>
public static class ChaosStorage
{
    public const string PostgreSql = "PostgreSql";
    public const string SqlServer = "SqlServer";
    public const string Redis = "Redis";

    public static readonly string[] All = new[] { PostgreSql, SqlServer, Redis };

    /// <summary>Returns the storage name as written in <see cref="All"/>, whatever the case of <paramref name="name"/>.</summary>
    public static string GetKnownName(string name)
    {
        foreach (string known in All)
        {
            if (string.Equals(known, name, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        throw new ArgumentException($"Unknown storage '{name}'. Use one of: {string.Join(", ", All)}.");
    }

    /// <summary>
    /// A storage of the given kind. <paramref name="scope"/> is the schema (PostgreSQL, SQL Server) or the
    /// key prefix (Redis), so each run starts empty.
    /// </summary>
    public static IJobStorage Create(string kind, string connectionString, string scope)
    {
        if (kind == PostgreSql)
        {
            return new PostgreSqlJobStorage(new PostgreSqlStorageOptions { ConnectionString = connectionString, Schema = scope });
        }

        if (kind == SqlServer)
        {
            return new SqlServerJobStorage(new SqlServerStorageOptions { ConnectionString = connectionString, Schema = scope });
        }

        if (kind == Redis)
        {
            return new RedisJobStorage(new RedisStorageOptions { ConnectionString = connectionString, Prefix = scope });
        }

        throw new ArgumentException($"Unknown storage '{kind}'.", nameof(kind));
    }

    public static async ValueTask DisposeAsync(IJobStorage storage)
    {
        if (storage is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else if (storage is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <summary>Starts the database of <paramref name="kind"/> in a container.</summary>
    public static async Task<DatabaseContainer> StartDatabaseAsync(string kind)
    {
        if (kind == PostgreSql)
        {
            PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await container.StartAsync();
            return new DatabaseContainer(container, container.GetConnectionString());
        }

        if (kind == SqlServer)
        {
            MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
            await container.StartAsync();
            string connectionString = await CreateSqlServerDatabaseAsync(container.GetConnectionString());
            return new DatabaseContainer(container, connectionString);
        }

        if (kind == Redis)
        {
            RedisContainer container = new RedisBuilder("redis:7-alpine").Build();
            await container.StartAsync();
            return new DatabaseContainer(container, container.GetConnectionString());
        }

        throw new ArgumentException($"Unknown storage '{kind}'.", nameof(kind));
    }

    /// <summary>A database with READ_COMMITTED_SNAPSHOT on, as Azure SQL has by default.</summary>
    private static async Task<string> CreateSqlServerDatabaseAsync(string serverConnectionString)
    {
        await using (SqlConnection connection = new SqlConnection(serverConnectionString))
        {
            await connection.OpenAsync();
            await using SqlCommand command = new SqlCommand("create database kairo_chaos; alter database kairo_chaos set read_committed_snapshot on;", connection);
            await command.ExecuteNonQueryAsync();
        }

        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(serverConnectionString);
        builder.InitialCatalog = "kairo_chaos";
        return builder.ConnectionString;
    }
}

/// <summary>A database container and the connection string of the database the servers use.</summary>
public sealed class DatabaseContainer : IAsyncDisposable
{
    private readonly IAsyncDisposable _container;

    public DatabaseContainer(IAsyncDisposable container, string connectionString)
    {
        _container = container;
        ConnectionString = connectionString;
    }

    public string ConnectionString { get; }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

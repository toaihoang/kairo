using Kairo.Storage;
using Kairo.Storage.InMemory;
using Kairo.Storage.JsonFile;
using Kairo.Storage.PostgreSql;
using Kairo.Storage.Redis;
using Kairo.Storage.SqlServer;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Kairo.Benchmarks;

/// <summary>
/// Creates an empty storage of each kind. The database containers start once per process and are removed
/// when it exits; every storage gets its own schema, key prefix or folder.
/// </summary>
public static class Storages
{
    public const string InMemory = "InMemory";
    public const string JsonFile = "JsonFile";
    public const string PostgreSql = "PostgreSql";
    public const string SqlServer = "SqlServer";
    public const string Redis = "Redis";

    public static readonly string[] All = new[] { InMemory, JsonFile, PostgreSql, SqlServer, Redis };

    private static readonly SemaphoreSlim s_startLock = new SemaphoreSlim(1, 1);
    private static PostgreSqlContainer? s_postgreSql;
    private static string? s_sqlServerConnectionString;
    private static RedisContainer? s_redis;

    public static async Task<IJobStorage> CreateAsync(string name)
    {
        string unique = "bench_" + Guid.NewGuid().ToString("N");

        if (name == InMemory)
        {
            return new InMemoryJobStorage();
        }

        if (name == JsonFile)
        {
            string folder = Path.Combine(Path.GetTempPath(), "kairo-benchmarks", unique);
            return new JsonFileJobStorage(new JsonFileStorageOptions { Path = Path.Combine(folder, "kairo.json") });
        }

        if (name == PostgreSql)
        {
            string connectionString = await StartPostgreSqlAsync();
            PostgreSqlJobStorage storage = new PostgreSqlJobStorage(new PostgreSqlStorageOptions { ConnectionString = connectionString, Schema = unique });
            await storage.GetServersAsync(CancellationToken.None); // Creates the tables before the measurement.
            return storage;
        }

        if (name == SqlServer)
        {
            string connectionString = await StartSqlServerAsync();
            SqlServerJobStorage storage = new SqlServerJobStorage(new SqlServerStorageOptions { ConnectionString = connectionString, Schema = unique });
            await storage.GetServersAsync(CancellationToken.None);
            return storage;
        }

        if (name == Redis)
        {
            string connectionString = await StartRedisAsync();
            return new RedisJobStorage(new RedisStorageOptions { ConnectionString = connectionString, Prefix = unique });
        }

        throw new ArgumentException($"Unknown storage '{name}'. Use one of: {string.Join(", ", All)}.", nameof(name));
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

    private static async Task<string> StartPostgreSqlAsync()
    {
        await s_startLock.WaitAsync();
        try
        {
            if (s_postgreSql is null)
            {
                PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();
                await container.StartAsync();
                s_postgreSql = container;
            }

            return s_postgreSql.GetConnectionString();
        }
        finally
        {
            s_startLock.Release();
        }
    }

    /// <summary>A database with READ_COMMITTED_SNAPSHOT on, as Azure SQL has by default.</summary>
    private static async Task<string> StartSqlServerAsync()
    {
        await s_startLock.WaitAsync();
        try
        {
            if (s_sqlServerConnectionString is null)
            {
                MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                await container.StartAsync();

                await using (SqlConnection connection = new SqlConnection(container.GetConnectionString()))
                {
                    await connection.OpenAsync();
                    await using SqlCommand command = new SqlCommand("create database kairo_bench; alter database kairo_bench set read_committed_snapshot on;", connection);
                    await command.ExecuteNonQueryAsync();
                }

                s_sqlServerConnectionString = new SqlConnectionStringBuilder(container.GetConnectionString()) { InitialCatalog = "kairo_bench" }.ConnectionString;
            }

            return s_sqlServerConnectionString;
        }
        finally
        {
            s_startLock.Release();
        }
    }

    private static async Task<string> StartRedisAsync()
    {
        await s_startLock.WaitAsync();
        try
        {
            if (s_redis is null)
            {
                RedisContainer container = new RedisBuilder("redis:7-alpine").Build();
                await container.StartAsync();
                s_redis = container;
            }

            return s_redis.GetConnectionString();
        }
        finally
        {
            s_startLock.Release();
        }
    }
}

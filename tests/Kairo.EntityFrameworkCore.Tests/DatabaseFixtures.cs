using Microsoft.Data.SqlClient;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Kairo.EntityFrameworkCore.Tests;

/// <summary>
/// One PostgreSQL container for the group. Each test gets its own database, because EF Core keeps its
/// migration history per database.
/// </summary>
public sealed class PostgreSqlServerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async Task<string> CreateDatabaseAsync()
    {
        string databaseName = "kairo_ef_" + Guid.NewGuid().ToString("N");
        await using (NpgsqlConnection connection = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using NpgsqlCommand command = new NpgsqlCommand("create database " + databaseName, connection);
            await command.ExecuteNonQueryAsync();
        }

        NpgsqlConnectionStringBuilder builder = new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = databaseName };
        return builder.ConnectionString;
    }

    public Task InitializeAsync()
    {
        return _container.StartAsync();
    }

    public Task DisposeAsync()
    {
        return _container.DisposeAsync().AsTask();
    }
}

/// <summary>One SQL Server container for the group; each test gets its own database.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();

    public async Task<string> CreateDatabaseAsync()
    {
        string databaseName = "kairo_ef_" + Guid.NewGuid().ToString("N");
        await using (SqlConnection connection = new SqlConnection(_container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using SqlCommand command = new SqlCommand("create database " + databaseName, connection);
            await command.ExecuteNonQueryAsync();
        }

        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = databaseName };
        return builder.ConnectionString;
    }

    public Task InitializeAsync()
    {
        return _container.StartAsync();
    }

    public Task DisposeAsync()
    {
        return _container.DisposeAsync().AsTask();
    }
}

[CollectionDefinition(Name)]
public sealed class SharedPostgreSql : ICollectionFixture<PostgreSqlServerFixture>
{
    public const string Name = "PostgreSql";
}

[CollectionDefinition(Name)]
public sealed class SharedSqlServer : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}

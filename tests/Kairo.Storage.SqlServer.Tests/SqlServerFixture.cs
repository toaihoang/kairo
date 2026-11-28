using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Kairo.Storage.SqlServer.Tests;

/// <summary>
/// One SQL Server container for all tests in the group. Each test uses its own schema, so tests never
/// see each other's jobs.
/// </summary>
/// <remarks>
/// The tests run in a database with READ_COMMITTED_SNAPSHOT on, as Azure SQL has by default. Reads then do
/// not wait for writers, so the storage's own locks must keep it correct; with plain locking reads, many
/// races would be hidden.
/// </remarks>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private const string DatabaseName = "kairo_tests";

    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private string? _connectionString;

    public string ConnectionString => _connectionString ?? throw new InvalidOperationException("The container has not started.");

    public static string NewSchemaName()
    {
        return "kairo_test_" + Guid.NewGuid().ToString("N");
    }

    public SqlServerJobStorage CreateStorage(string? schema = null)
    {
        SqlServerStorageOptions options = new SqlServerStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = schema ?? NewSchemaName(),
        };
        return new SqlServerJobStorage(options);
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        string master = _container.GetConnectionString();
        await using (SqlConnection connection = new SqlConnection(master))
        {
            await connection.OpenAsync();
            const string Sql = $"create database {DatabaseName}; alter database {DatabaseName} set read_committed_snapshot on;";
            await using SqlCommand command = new SqlCommand(Sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(master) { InitialCatalog = DatabaseName };
        _connectionString = builder.ConnectionString;
    }

    public Task DisposeAsync()
    {
        return _container.DisposeAsync().AsTask();
    }
}

/// <summary>The tests that share one <see cref="SqlServerFixture"/>.</summary>
[CollectionDefinition(Name)]
public sealed class SharedSqlServer : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}

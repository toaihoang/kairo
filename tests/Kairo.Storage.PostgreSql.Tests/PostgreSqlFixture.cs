using Testcontainers.PostgreSql;

namespace Kairo.Storage.PostgreSql.Tests;

/// <summary>
/// One PostgreSQL container for all tests in the group. Each test uses its own schema,
/// so tests never see each other's jobs.
/// </summary>
public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    /// <summary>A unique schema name, 43 characters, within PostgreSQL's 63-character limit.</summary>
    public static string NewSchemaName()
    {
        return "kairo_test_" + Guid.NewGuid().ToString("N");
    }

    public PostgreSqlJobStorage CreateStorage(string? schema = null)
    {
        string schemaName = NewSchemaName();
        if (schema is not null)
        {
            schemaName = schema;
        }

        PostgreSqlStorageOptions options = new PostgreSqlStorageOptions
        {
            ConnectionString = ConnectionString,
            Schema = schemaName,
        };
        return new PostgreSqlJobStorage(options);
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

/// <summary>The tests that share one <see cref="PostgreSqlFixture"/>.</summary>
[CollectionDefinition(Name)]
public sealed class SharedPostgreSql : ICollectionFixture<PostgreSqlFixture>
{
    public const string Name = "PostgreSql";
}

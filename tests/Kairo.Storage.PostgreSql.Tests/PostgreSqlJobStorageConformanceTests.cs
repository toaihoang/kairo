using Kairo.Storage.Testing;

namespace Kairo.Storage.PostgreSql.Tests;

/// <summary>Runs the shared storage conformance tests against PostgreSQL.</summary>
[Collection(SharedPostgreSql.Name)]
public class PostgreSqlJobStorageConformanceTests : JobStorageConformanceTests, IAsyncLifetime
{
    private readonly PostgreSqlFixture _fixture;
    private readonly List<PostgreSqlJobStorage> _storages = new List<PostgreSqlJobStorage>();

    public PostgreSqlJobStorageConformanceTests(PostgreSqlFixture fixture)
    {
        _fixture = fixture;
    }

    protected override Task<IJobStorage> CreateStorageAsync()
    {
        PostgreSqlJobStorage storage = _fixture.CreateStorage();
        _storages.Add(storage);
        return Task.FromResult<IJobStorage>(storage);
    }

    public Task InitializeAsync()
    {
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (PostgreSqlJobStorage storage in _storages)
        {
            await storage.DisposeAsync();
        }
    }
}

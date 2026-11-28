using Kairo.Storage.Testing;

namespace Kairo.Storage.SqlServer.Tests;

/// <summary>Runs the shared storage conformance tests against SQL Server.</summary>
[Collection(SharedSqlServer.Name)]
public sealed class SqlServerJobStorageConformanceTests : JobStorageConformanceTests, IDisposable
{
    private readonly SqlServerFixture _fixture;
    private readonly List<SqlServerJobStorage> _storages = new List<SqlServerJobStorage>();

    public SqlServerJobStorageConformanceTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        foreach (SqlServerJobStorage storage in _storages)
        {
            storage.Dispose();
        }
    }

    protected override Task<IJobStorage> CreateStorageAsync()
    {
        SqlServerJobStorage storage = _fixture.CreateStorage();
        _storages.Add(storage);
        return Task.FromResult<IJobStorage>(storage);
    }
}

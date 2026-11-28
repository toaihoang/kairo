using Kairo.Storage.Testing;

namespace Kairo.Storage.Redis.Tests;

/// <summary>Runs the shared storage conformance tests against Redis.</summary>
[Collection(SharedRedis.Name)]
public sealed class RedisJobStorageConformanceTests : JobStorageConformanceTests
{
    private readonly RedisFixture _fixture;

    public RedisJobStorageConformanceTests(RedisFixture fixture)
    {
        _fixture = fixture;
    }

    protected override Task<IJobStorage> CreateStorageAsync()
    {
        return Task.FromResult<IJobStorage>(_fixture.CreateStorage());
    }
}

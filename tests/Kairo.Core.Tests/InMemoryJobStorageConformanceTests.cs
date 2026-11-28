using Kairo.Storage;
using Kairo.Storage.InMemory;
using Kairo.Storage.Testing;

namespace Kairo.Core.Tests;

/// <summary>Runs the shared storage conformance tests against the in-memory storage.</summary>
public class InMemoryJobStorageConformanceTests : JobStorageConformanceTests
{
    protected override Task<IJobStorage> CreateStorageAsync()
    {
        IJobStorage storage = new InMemoryJobStorage();
        return Task.FromResult(storage);
    }
}

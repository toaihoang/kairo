using Kairo.Storage.Testing;

namespace Kairo.Storage.JsonFile.Tests;

/// <summary>Runs the shared storage conformance tests against the JSON file storage, each in a new folder.</summary>
public sealed class JsonFileJobStorageConformanceTests : JobStorageConformanceTests, IDisposable
{
    private readonly List<JsonFileJobStorage> _storages = new List<JsonFileJobStorage>();
    private readonly List<TemporaryFolder> _folders = new List<TemporaryFolder>();

    public void Dispose()
    {
        foreach (JsonFileJobStorage storage in _storages)
        {
            storage.Dispose();
        }

        foreach (TemporaryFolder folder in _folders)
        {
            folder.Dispose();
        }
    }

    protected override Task<IJobStorage> CreateStorageAsync()
    {
        TemporaryFolder folder = new TemporaryFolder();
        _folders.Add(folder);
        JsonFileJobStorage storage = new JsonFileJobStorage(new JsonFileStorageOptions { Path = folder.File() });
        _storages.Add(storage);
        return Task.FromResult<IJobStorage>(storage);
    }
}

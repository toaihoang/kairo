namespace Kairo.Storage.JsonFile.Tests;

/// <summary>A new, empty folder for one test, deleted with everything in it at the end.</summary>
public sealed class TemporaryFolder : IDisposable
{
    public TemporaryFolder()
    {
        FullPath = Path.Combine(Path.GetTempPath(), "kairo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(FullPath);
    }

    public string FullPath { get; }

    /// <summary>The snapshot path of a storage in this folder.</summary>
    public string File(string name = "kairo.json")
    {
        return Path.Combine(FullPath, name);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(FullPath, recursive: true);
        }
        catch (IOException)
        {
            // A storage that a failing test left open still holds its files; the temp folder is cleaned later.
        }
    }
}

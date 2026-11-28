namespace Kairo.Storage.JsonFile;

/// <summary>Settings of the JSON file storage.</summary>
public sealed class JsonFileStorageOptions
{
    /// <summary>
    /// The snapshot file, for example "data/kairo.json". The journal and the lock file sit next to it,
    /// as "kairo.json.journal" and "kairo.json.lock". The folder is created when it is missing.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// The number of journal lines after which the records are written to a new snapshot and the journal
    /// starts over, so a restart reads little. Each change is one line. The default is 10,000.
    /// </summary>
    public int CompactAfterEntries { get; set; } = 10_000;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
        {
            throw new ArgumentException("Set the Path of the JSON file storage.");
        }

        if (CompactAfterEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(CompactAfterEntries), CompactAfterEntries, "CompactAfterEntries must be at least 1.");
        }
    }
}

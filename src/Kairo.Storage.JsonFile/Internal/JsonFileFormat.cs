using System.Text.Json.Serialization;
using Kairo.Storage.InMemory;

namespace Kairo.Storage.JsonFile.Internal;

/// <summary>The kinds of journal lines; one per kind of change, plus the header.</summary>
internal enum JournalEntryKind
{
    Header,
    JobChanged,
    JobDeleted,
    HistoryAdded,
    RecurringJobChanged,
    LockChanged,
    LockRemoved,
    ServerChanged,
    ServerRemoved,
    BatchChanged,
    BatchDeleted,
    UserChanged,
    UserDeleted,
}

/// <summary>
/// One line of the journal: the new value of a record, or its removal. The first line is a header with the
/// generation of the snapshot that the journal continues; a journal of another generation is ignored.
/// </summary>
internal sealed record JournalEntry
{
    public required JournalEntryKind Kind { get; init; }

    public long? Generation { get; init; }

    /// <summary>The job id of a deletion or a history entry, the lock name, server id or batch id of a removal.</summary>
    public string? Id { get; init; }

    public JobRecord? Job { get; init; }

    public JobHistoryEntry? History { get; init; }

    public RecurringJobRecord? RecurringJob { get; init; }

    public LockSnapshot? Lock { get; init; }

    public ServerRecord? Server { get; init; }

    public BatchRecord? Batch { get; init; }

    public UserRecord? User { get; init; }
}

/// <summary>The snapshot file: every record, and the generation that journal headers must match.</summary>
internal sealed record SnapshotDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    public required long Generation { get; init; }

    public required IReadOnlyList<JobRecord> Jobs { get; init; }

    public required IReadOnlyDictionary<string, IReadOnlyList<JobHistoryEntry>> History { get; init; }

    public required IReadOnlyList<RecurringJobRecord> RecurringJobs { get; init; }

    public required IReadOnlyList<LockSnapshot> Locks { get; init; }

    public required IReadOnlyList<ServerRecord> Servers { get; init; }

    /// <summary>Missing in files written before batches existed.</summary>
    public IReadOnlyList<BatchRecord>? Batches { get; init; }

    /// <summary>Missing in files written before dashboard accounts existed.</summary>
    public IReadOnlyList<UserRecord>? Users { get; init; }
}

/// <summary>
/// Source-generated JSON metadata, so the storage needs no reflection (Native AOT). Enums are written as
/// names and null values are left out, so the files stay readable and the journal lines short.
/// </summary>
[JsonSourceGenerationOptions(
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(JournalEntry))]
[JsonSerializable(typeof(SnapshotDocument))]
internal sealed partial class JsonFileContext : JsonSerializerContext
{
}

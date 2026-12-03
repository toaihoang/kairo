using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kairo.Storage.SqlServer;

/// <summary>
/// Turns result rows into Kairo records. The column order matches the column lists in <see cref="SqlServerCommands"/>.
/// </summary>
internal static class SqlServerRecordReader
{
    public static JobRecord ReadJob(DbDataReader reader)
    {
        return new JobRecord
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Queue = reader.GetString(2),
            Payload = GetNullableString(reader, 3),
            State = (JobState)reader.GetInt16(4),
            CreatedAt = GetTime(reader, 5),
            DueAt = GetTime(reader, 6),
            Attempt = reader.GetInt32(7),
            MaxAttempts = reader.GetInt32(8),
            IdempotencyKey = GetNullableString(reader, 9),
            RecurringJobName = GetNullableString(reader, 10),
            LeaseOwner = GetNullableString(reader, 11),
            LeaseExpiresAt = GetNullableTime(reader, 12),
            CompletedAt = GetNullableTime(reader, 13),
            LastError = ReadError(reader, 14),
            ParentJobId = GetNullableString(reader, 17),
            ContinueWhen = (ContinueWhen)reader.GetInt16(18),
            TraceParent = GetNullableString(reader, 19),
            TraceState = GetNullableString(reader, 20),
            BatchId = GetNullableString(reader, 21),
            ParentBatchId = GetNullableString(reader, 22),
        };
    }

    public static UserRecord ReadUser(DbDataReader reader)
    {
        return new UserRecord
        {
            NormalizedUserName = reader.GetString(0),
            UserName = reader.GetString(1),
            PasswordHash = reader.GetString(2),
            Role = (UserRole)reader.GetInt16(3),
            IsDisabled = reader.GetBoolean(4),
            FailedSignInCount = reader.GetInt32(5),
            LockedUntil = GetNullableTime(reader, 6),
            SecurityStamp = reader.GetString(7),
            CreatedAt = GetTime(reader, 8),
            LastSignInAt = GetNullableTime(reader, 9),
        };
    }

    public static BatchRecord ReadBatch(DbDataReader reader)
    {
        return new BatchRecord
        {
            Id = reader.GetString(0),
            CreatedAt = GetTime(reader, 1),
            JobCount = reader.GetInt32(2),
            SucceededCount = reader.GetInt32(3),
            FailedCount = reader.GetInt32(4),
            CompletedAt = GetNullableTime(reader, 5),
        };
    }

    public static JobHistoryEntry ReadHistoryEntry(DbDataReader reader)
    {
        return new JobHistoryEntry(
            GetTime(reader, 0),
            (JobState)reader.GetInt16(1),
            GetNullableString(reader, 2),
            GetNullableString(reader, 3),
            ReadError(reader, 4));
    }

    public static RecurringJobRecord ReadRecurringJob(DbDataReader reader)
    {
        return new RecurringJobRecord
        {
            Name = reader.GetString(0),
            JobName = reader.GetString(1),
            Cron = reader.GetString(2),
            TimeZoneId = GetNullableString(reader, 3),
            Queue = GetNullableString(reader, 4),
            Payload = GetNullableString(reader, 5),
            Misfire = (Misfire)reader.GetInt16(6),
            PreventOverlap = reader.GetBoolean(7),
            IsPaused = reader.GetBoolean(8),
            NextRunAt = GetNullableTime(reader, 9),
            LastJobId = GetNullableString(reader, 10),
            UpdatedAt = GetTime(reader, 11),
        };
    }

    public static ServerRecord ReadServer(DbDataReader reader)
    {
        return new ServerRecord
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            ApplicationName = reader.GetString(2),
            Queues = ReadQueues(reader.GetString(3)),
            WorkerCount = reader.GetInt32(4),
            StartedAt = GetTime(reader, 5),
            HeartbeatAt = GetTime(reader, 6),
        };
    }

    /// <summary>
    /// The queues of a server, stored as a JSON array: queue names may hold any character, and the
    /// JSON functions of SQL Server are not needed, since only .NET reads the value.
    /// </summary>
    public static string WriteQueues(IReadOnlyList<string> queues)
    {
        return JsonSerializer.Serialize(queues.ToArray(), SqlServerJsonContext.Default.StringArray);
    }

    public static DateTimeOffset? GetNullableTime(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return GetTime(reader, ordinal);
    }

    private static string[] ReadQueues(string json)
    {
        string[]? queues = JsonSerializer.Deserialize(json, SqlServerJsonContext.Default.StringArray);
        return queues ?? Array.Empty<string>();
    }

    /// <summary>Reads the three error columns that start at <paramref name="typeOrdinal"/> (type, message, details).</summary>
    private static JobError? ReadError(DbDataReader reader, int typeOrdinal)
    {
        string? type = GetNullableString(reader, typeOrdinal);
        if (type is null)
        {
            return null;
        }

        string message = GetNullableString(reader, typeOrdinal + 1) ?? string.Empty;
        string? details = GetNullableString(reader, typeOrdinal + 2);
        return new JobError(type, message, details);
    }

    private static DateTimeOffset GetTime(DbDataReader reader, int ordinal)
    {
        return reader.GetFieldValue<DateTimeOffset>(ordinal);
    }

    public static string? GetNullableString(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return reader.GetString(ordinal);
    }
}

/// <summary>Source-generated JSON metadata, so reading and writing queue lists needs no reflection.</summary>
[JsonSerializable(typeof(string[]))]
internal sealed partial class SqlServerJsonContext : JsonSerializerContext
{
}

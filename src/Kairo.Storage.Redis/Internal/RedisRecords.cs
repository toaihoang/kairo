using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

namespace Kairo.Storage.Redis.Internal;

/// <summary>
/// Converts Kairo records to and from what the scripts store: job and recurring job hashes, whose field
/// names the scripts use too, JSON history entries and JSON server records. Times are microseconds since
/// 1970, so precision below a microsecond is lost, as in PostgreSQL.
/// </summary>
internal static class RedisRecords
{
    private const long TicksPerMicrosecond = 10;

    public static string ToMicroseconds(DateTimeOffset time)
    {
        long microseconds = (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TicksPerMicrosecond;
        return microseconds.ToString(CultureInfo.InvariantCulture);
    }

    public static string ToMicroseconds(DateTimeOffset? time)
    {
        if (!time.HasValue)
        {
            return string.Empty;
        }

        return ToMicroseconds(time.Value);
    }

    public static DateTimeOffset FromMicroseconds(string microseconds)
    {
        long value = long.Parse(microseconds, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return new DateTimeOffset(DateTimeOffset.UnixEpoch.UtcTicks + (value * TicksPerMicrosecond), TimeSpan.Zero);
    }

    /// <summary>The job as "count, field, value, ...", leaving out empty fields, for <see cref="RedisScripts.Create"/>.</summary>
    public static void AddJobFields(List<RedisValue> arguments, JobRecord job)
    {
        List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
        AddField(fields, "id", job.Id);
        AddField(fields, "name", job.Name);
        AddField(fields, "queue", job.Queue);
        AddField(fields, "payload", job.Payload);
        AddField(fields, "state", Number((int)job.State));
        AddField(fields, "created", ToMicroseconds(job.CreatedAt));
        AddField(fields, "due", ToMicroseconds(job.DueAt));
        AddField(fields, "attempt", Number(job.Attempt));
        AddField(fields, "max_attempts", Number(job.MaxAttempts));
        AddField(fields, "idem", job.IdempotencyKey);
        AddField(fields, "recurring", job.RecurringJobName);
        AddField(fields, "lease_owner", job.LeaseOwner);
        AddField(fields, "lease_expires", NullableTime(job.LeaseExpiresAt));
        AddField(fields, "completed", NullableTime(job.CompletedAt));
        if (job.LastError is not null)
        {
            AddField(fields, "err_type", job.LastError.Type);
            fields.Add(new KeyValuePair<string, string>("err_msg", job.LastError.Message));
            AddField(fields, "err_details", job.LastError.Details);
        }

        AddField(fields, "parent", job.ParentJobId);
        AddField(fields, "continue_when", Number((int)job.ContinueWhen));
        AddField(fields, "trace_parent", job.TraceParent);
        AddField(fields, "trace_state", job.TraceState);
        AddField(fields, "batch", job.BatchId);
        AddField(fields, "parent_batch", job.ParentBatchId);

        AddCountedFields(arguments, fields);
    }

    /// <summary>A job from its hash fields, as "field, value, field, value, ...".</summary>
    public static JobRecord ReadJob(RedisValue[] flat)
    {
        Dictionary<string, string> fields = ToDictionary(flat);
        JobError? lastError = null;
        if (fields.TryGetValue("err_type", out string? errorType))
        {
            lastError = new JobError(errorType, fields.GetValueOrDefault("err_msg") ?? string.Empty, fields.GetValueOrDefault("err_details"));
        }

        return new JobRecord
        {
            Id = fields["id"],
            Name = fields["name"],
            Queue = fields["queue"],
            Payload = fields.GetValueOrDefault("payload"),
            State = (JobState)int.Parse(fields["state"], CultureInfo.InvariantCulture),
            CreatedAt = FromMicroseconds(fields["created"]),
            DueAt = FromMicroseconds(fields["due"]),
            Attempt = int.Parse(fields["attempt"], CultureInfo.InvariantCulture),
            MaxAttempts = int.Parse(fields["max_attempts"], CultureInfo.InvariantCulture),
            IdempotencyKey = fields.GetValueOrDefault("idem"),
            RecurringJobName = fields.GetValueOrDefault("recurring"),
            LeaseOwner = fields.GetValueOrDefault("lease_owner"),
            LeaseExpiresAt = NullableTime(fields, "lease_expires"),
            CompletedAt = NullableTime(fields, "completed"),
            LastError = lastError,
            ParentJobId = fields.GetValueOrDefault("parent"),
            ContinueWhen = (ContinueWhen)int.Parse(fields.GetValueOrDefault("continue_when") ?? "0", CultureInfo.InvariantCulture),
            TraceParent = fields.GetValueOrDefault("trace_parent"),
            TraceState = fields.GetValueOrDefault("trace_state"),
            BatchId = fields.GetValueOrDefault("batch"),
            ParentBatchId = fields.GetValueOrDefault("parent_batch"),
        };
    }

    /// <summary>The account as "count, field, value, ...", for <see cref="RedisScripts.SaveUser"/>.</summary>
    public static void AddUserFields(List<RedisValue> arguments, UserRecord user)
    {
        List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
        AddField(fields, "normalized", user.NormalizedUserName);
        AddField(fields, "name", user.UserName);
        AddField(fields, "password", user.PasswordHash);
        AddField(fields, "role", Number((int)user.Role));
        AddField(fields, "disabled", Flag(user.IsDisabled));
        AddField(fields, "failed", Number(user.FailedSignInCount));
        AddField(fields, "locked_until", NullableTime(user.LockedUntil));
        AddField(fields, "stamp", user.SecurityStamp);
        AddField(fields, "created", ToMicroseconds(user.CreatedAt));
        AddField(fields, "last_sign_in", NullableTime(user.LastSignInAt));
        AddCountedFields(arguments, fields);
    }

    /// <summary>An account from its hash fields, as "field, value, field, value, ...".</summary>
    public static UserRecord ReadUser(RedisValue[] flat)
    {
        Dictionary<string, string> fields = ToDictionary(flat);
        return new UserRecord
        {
            NormalizedUserName = fields["normalized"],
            UserName = fields["name"],
            PasswordHash = fields["password"],
            Role = (UserRole)int.Parse(fields["role"], CultureInfo.InvariantCulture),
            IsDisabled = fields["disabled"] == "1",
            FailedSignInCount = int.Parse(fields["failed"], CultureInfo.InvariantCulture),
            LockedUntil = NullableTime(fields, "locked_until"),
            SecurityStamp = fields["stamp"],
            CreatedAt = FromMicroseconds(fields["created"]),
            LastSignInAt = NullableTime(fields, "last_sign_in"),
        };
    }

    /// <summary>A batch from its hash fields, as "field, value, field, value, ...".</summary>
    public static BatchRecord ReadBatch(RedisValue[] flat)
    {
        Dictionary<string, string> fields = ToDictionary(flat);
        return new BatchRecord
        {
            Id = fields["id"],
            CreatedAt = FromMicroseconds(fields["created"]),
            JobCount = int.Parse(fields["job_count"], CultureInfo.InvariantCulture),
            SucceededCount = int.Parse(fields["succeeded"], CultureInfo.InvariantCulture),
            FailedCount = int.Parse(fields["failed"], CultureInfo.InvariantCulture),
            CompletedAt = NullableTime(fields, "completed"),
        };
    }

    /// <summary>The recurring job as "count, field, value, ...", for <see cref="RedisScripts.SaveRecurring"/>.</summary>
    public static void AddRecurringFields(List<RedisValue> arguments, RecurringJobRecord record)
    {
        List<KeyValuePair<string, string>> fields = new List<KeyValuePair<string, string>>();
        AddField(fields, "name", record.Name);
        AddField(fields, "job_name", record.JobName);
        AddField(fields, "cron", record.Cron);
        AddField(fields, "tz", record.TimeZoneId);
        AddField(fields, "queue", record.Queue);
        AddField(fields, "payload", record.Payload);
        AddField(fields, "misfire", Number((int)record.Misfire));
        AddField(fields, "prevent_overlap", Flag(record.PreventOverlap));
        AddField(fields, "paused", Flag(record.IsPaused));
        AddField(fields, "next_run", NullableTime(record.NextRunAt));
        AddField(fields, "last_job", record.LastJobId);
        AddField(fields, "updated", ToMicroseconds(record.UpdatedAt));
        AddCountedFields(arguments, fields);
    }

    public static RecurringJobRecord ReadRecurringJob(HashEntry[] entries)
    {
        Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (HashEntry entry in entries)
        {
            fields[entry.Name.ToString()] = entry.Value.ToString();
        }

        return new RecurringJobRecord
        {
            Name = fields["name"],
            JobName = fields["job_name"],
            Cron = fields["cron"],
            TimeZoneId = fields.GetValueOrDefault("tz"),
            Queue = fields.GetValueOrDefault("queue"),
            Payload = fields.GetValueOrDefault("payload"),
            Misfire = (Misfire)int.Parse(fields["misfire"], CultureInfo.InvariantCulture),
            PreventOverlap = fields["prevent_overlap"] == "1",
            IsPaused = fields["paused"] == "1",
            NextRunAt = NullableTime(fields, "next_run"),
            LastJobId = fields.GetValueOrDefault("last_job"),
            UpdatedAt = FromMicroseconds(fields["updated"]),
        };
    }

    public static JobHistoryEntry ReadHistoryEntry(string json)
    {
        HistoryLine line = JsonSerializer.Deserialize(json, RedisJsonContext.Default.HistoryLine)
            ?? throw new InvalidDataException("A Kairo history entry in Redis is empty.");

        JobError? error = null;
        if (line.ErrorType is not null)
        {
            error = new JobError(line.ErrorType, line.ErrorMessage ?? string.Empty, line.ErrorDetails);
        }

        return new JobHistoryEntry(FromMicroseconds(line.At), (JobState)line.State, line.Owner, line.Reason, error);
    }

    public static string WriteServer(ServerRecord server)
    {
        StoredServer stored = new StoredServer(
            server.Id,
            server.Name,
            server.ApplicationName,
            server.Queues.ToArray(),
            server.WorkerCount,
            ToMicroseconds(server.StartedAt),
            ToMicroseconds(server.HeartbeatAt));
        return JsonSerializer.Serialize(stored, RedisJsonContext.Default.StoredServer);
    }

    public static ServerRecord ReadServer(string json)
    {
        StoredServer stored = JsonSerializer.Deserialize(json, RedisJsonContext.Default.StoredServer)
            ?? throw new InvalidDataException("A Kairo server record in Redis is empty.");

        return new ServerRecord
        {
            Id = stored.Id,
            Name = stored.Name,
            ApplicationName = stored.ApplicationName,
            Queues = stored.Queues,
            WorkerCount = stored.WorkerCount,
            StartedAt = FromMicroseconds(stored.StartedAt),
            HeartbeatAt = FromMicroseconds(stored.HeartbeatAt),
        };
    }

    public static string Number(int value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string Flag(bool value)
    {
        if (value)
        {
            return "1";
        }

        return "0";
    }

    private static string? NullableTime(DateTimeOffset? time)
    {
        if (!time.HasValue)
        {
            return null;
        }

        return ToMicroseconds(time.Value);
    }

    private static DateTimeOffset? NullableTime(Dictionary<string, string> fields, string name)
    {
        if (!fields.TryGetValue(name, out string? value))
        {
            return null;
        }

        return FromMicroseconds(value);
    }

    private static void AddField(List<KeyValuePair<string, string>> fields, string name, string? value)
    {
        if (value is not null)
        {
            fields.Add(new KeyValuePair<string, string>(name, value));
        }
    }

    private static void AddCountedFields(List<RedisValue> arguments, List<KeyValuePair<string, string>> fields)
    {
        arguments.Add(fields.Count);
        foreach (KeyValuePair<string, string> field in fields)
        {
            arguments.Add(field.Key);
            arguments.Add(field.Value);
        }
    }

    private static Dictionary<string, string> ToDictionary(RedisValue[] flat)
    {
        Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < flat.Length; i += 2)
        {
            fields[flat[i].ToString()] = flat[i + 1].ToString();
        }

        return fields;
    }
}

/// <summary>A history entry as the scripts write it; "at" is microseconds as a string.</summary>
internal sealed record HistoryLine(string At, int State, string? Owner, string? Reason, string? ErrorType, string? ErrorMessage, string? ErrorDetails);

/// <summary>A server record as stored in the servers hash.</summary>
internal sealed record StoredServer(string Id, string Name, string ApplicationName, string[] Queues, int WorkerCount, string StartedAt, string HeartbeatAt);

/// <summary>Source-generated JSON metadata, so the storage needs no reflection (Native AOT).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HistoryLine))]
[JsonSerializable(typeof(StoredServer))]
internal sealed partial class RedisJsonContext : JsonSerializerContext
{
}

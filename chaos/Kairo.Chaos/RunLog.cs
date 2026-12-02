using System.Globalization;
using System.Text;

namespace Kairo.Chaos;

/// <summary>
/// The runs one worker finished, one line each, in its own file. Every line is handed to the operating system
/// at once, so it survives when the process is killed; a line cut off by the kill has no line end and is ignored
/// by <see cref="RunLogReader"/>.
/// </summary>
public sealed class RunLog : IDisposable
{
    public const string JobKind = "job";
    public const string TickKind = "tick";
    public const string BatchDoneKind = "batch";

    private readonly Lock _lock = new Lock();
    private readonly FileStream _stream;

    public RunLog(string folder)
    {
        string path = Path.Combine(folder, "runs-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".log");
        _stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    /// <summary>Line: job, the job's number, job id, attempt.</summary>
    public void WriteJobRun(int number, JobContext context)
    {
        Write(JobKind, number.ToString(CultureInfo.InvariantCulture), context);
    }

    /// <summary>Line: tick, the occurrence in Unix milliseconds, job id, attempt.</summary>
    public void WriteTickRun(JobContext context)
    {
        Write(TickKind, context.ScheduledAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), context);
    }

    /// <summary>Line: batch, the batch's number, job id of its continuation, attempt.</summary>
    public void WriteBatchDoneRun(int batchNumber, JobContext context)
    {
        Write(BatchDoneKind, batchNumber.ToString(CultureInfo.InvariantCulture), context);
    }

    public void Dispose()
    {
        _stream.Dispose();
    }

    private void Write(string kind, string key, JobContext context)
    {
        string attempt = context.Attempt.ToString(CultureInfo.InvariantCulture);
        string line = kind + "\t" + key + "\t" + context.JobId + "\t" + attempt + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(line);

        lock (_lock)
        {
            _stream.Write(bytes);
            _stream.Flush();
        }
    }
}

/// <summary>One finished run from a run log.</summary>
public sealed class RunRecord
{
    public required string Kind { get; init; }

    /// <summary>The job's number, the tick's occurrence in Unix milliseconds, or the batch's number.</summary>
    public required long Key { get; init; }

    public required string JobId { get; init; }

    public required int Attempt { get; init; }
}

/// <summary>Reads the run logs of every worker in a folder.</summary>
public static class RunLogReader
{
    public static List<RunRecord> ReadAll(string folder)
    {
        List<RunRecord> records = new List<RunRecord>();
        foreach (string path in Directory.GetFiles(folder, "runs-*.log"))
        {
            string text = ReadShared(path);
            AddCompleteLines(text, records);
        }

        return records;
    }

    private static string ReadShared(string path)
    {
        using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void AddCompleteLines(string text, List<RunRecord> records)
    {
        string[] lines = text.Split('\n');

        // The last part follows the last line end: empty, or a line the kill cut off.
        for (int index = 0; index < lines.Length - 1; index++)
        {
            RunRecord? record = Parse(lines[index]);
            if (record is not null)
            {
                records.Add(record);
            }
        }
    }

    private static RunRecord? Parse(string line)
    {
        string[] fields = line.Split('\t');
        if (fields.Length != 4)
        {
            return null;
        }

        bool hasKey = long.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long key);
        bool hasAttempt = int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out int attempt);
        if (!hasKey || !hasAttempt)
        {
            return null;
        }

        return new RunRecord { Kind = fields[0], Key = key, JobId = fields[2], Attempt = attempt };
    }
}

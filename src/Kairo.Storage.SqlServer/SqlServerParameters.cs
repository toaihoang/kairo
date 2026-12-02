using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;

namespace Kairo.Storage.SqlServer;

/// <summary>
/// Adds command parameters with an explicit SQL Server type and size, so the server reuses one plan
/// per command and a null value still has a type.
/// </summary>
internal static class SqlServerParameters
{
    // Longer than every key column: a value that does not fit fails in the insert, it is never cut off here.
    private const int KeySize = 4000;

    private static readonly SqlMetaData[] s_stringListColumns = new SqlMetaData[] { new SqlMetaData("value", SqlDbType.NVarChar, 450) };

    // The columns of {schema}.batch_job_list, in order (see the migration 0003).
    private static readonly SqlMetaData[] s_batchJobColumns = new SqlMetaData[]
    {
        new SqlMetaData("id", SqlDbType.NVarChar, 64),
        new SqlMetaData("name", SqlDbType.NVarChar, 200),
        new SqlMetaData("queue", SqlDbType.NVarChar, 100),
        new SqlMetaData("payload", SqlDbType.NVarChar, -1),
        new SqlMetaData("state", SqlDbType.SmallInt),
        new SqlMetaData("created_at", SqlDbType.DateTimeOffset, 0, 7),
        new SqlMetaData("due_at", SqlDbType.DateTimeOffset, 0, 7),
        new SqlMetaData("attempt", SqlDbType.Int),
        new SqlMetaData("max_attempts", SqlDbType.Int),
        new SqlMetaData("recurring_job_name", SqlDbType.NVarChar, 200),
        new SqlMetaData("completed_at", SqlDbType.DateTimeOffset, 0, 7),
        new SqlMetaData("continue_when", SqlDbType.SmallInt),
        new SqlMetaData("trace_parent", SqlDbType.NVarChar, -1),
        new SqlMetaData("trace_state", SqlDbType.NVarChar, -1),
    };

    /// <summary>A short text: an id, a name, a queue or a key.</summary>
    public static void AddText(SqlCommand command, string name, string? value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.NVarChar, KeySize);
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    /// <summary>A text of any length: a payload, an error, a reason.</summary>
    public static void AddLongText(SqlCommand command, string name, string? value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.NVarChar, -1);
        parameter.Value = (object?)value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    public static void AddInteger(SqlCommand command, string name, int value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.Int);
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public static void AddSmallInt(SqlCommand command, string name, int? value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.SmallInt);
        if (value.HasValue)
        {
            parameter.Value = (short)value.Value;
        }
        else
        {
            parameter.Value = DBNull.Value;
        }

        command.Parameters.Add(parameter);
    }

    public static void AddBoolean(SqlCommand command, string name, bool value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.Bit);
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>Times are stored in UTC, with .NET's full precision (datetimeoffset(7)).</summary>
    public static void AddTime(SqlCommand command, string name, DateTimeOffset? value)
    {
        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.DateTimeOffset);
        parameter.Scale = 7;
        if (value.HasValue)
        {
            parameter.Value = value.Value.ToUniversalTime();
        }
        else
        {
            parameter.Value = DBNull.Value;
        }

        command.Parameters.Add(parameter);
    }

    /// <summary>The jobs of a new batch as a table-valued parameter of the type {schema}.batch_job_list.</summary>
    public static void AddBatchJobs(SqlCommand command, string name, string schema, IReadOnlyList<JobRecord> jobs)
    {
        List<SqlDataRecord> rows = new List<SqlDataRecord>();
        foreach (JobRecord job in jobs)
        {
            SqlDataRecord row = new SqlDataRecord(s_batchJobColumns);
            row.SetString(0, job.Id);
            row.SetString(1, job.Name);
            row.SetString(2, job.Queue);
            SetNullableString(row, 3, job.Payload);
            row.SetInt16(4, (short)job.State);
            row.SetDateTimeOffset(5, job.CreatedAt.ToUniversalTime());
            row.SetDateTimeOffset(6, job.DueAt.ToUniversalTime());
            row.SetInt32(7, job.Attempt);
            row.SetInt32(8, job.MaxAttempts);
            SetNullableString(row, 9, job.RecurringJobName);
            SetNullableTime(row, 10, job.CompletedAt);
            row.SetInt16(11, (short)job.ContinueWhen);
            SetNullableString(row, 12, job.TraceParent);
            SetNullableString(row, 13, job.TraceState);
            rows.Add(row);
        }

        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.Structured);
        parameter.TypeName = "[" + schema + "].[batch_job_list]";
        parameter.Value = rows;
        command.Parameters.Add(parameter);
    }

    private static void SetNullableString(SqlDataRecord row, int ordinal, string? value)
    {
        if (value is null)
        {
            row.SetDBNull(ordinal);
        }
        else
        {
            row.SetString(ordinal, value);
        }
    }

    private static void SetNullableTime(SqlDataRecord row, int ordinal, DateTimeOffset? value)
    {
        if (value.HasValue)
        {
            row.SetDateTimeOffset(ordinal, value.Value.ToUniversalTime());
        }
        else
        {
            row.SetDBNull(ordinal);
        }
    }

    /// <summary>
    /// A list of strings as a table-valued parameter of the type {schema}.string_list, which works on
    /// every SQL Server version Kairo supports (STRING_SPLIT needs 2016).
    /// </summary>
    public static void AddTextList(SqlCommand command, string name, string schema, IEnumerable<string> values)
    {
        List<SqlDataRecord> rows = new List<SqlDataRecord>();
        foreach (string value in values)
        {
            SqlDataRecord row = new SqlDataRecord(s_stringListColumns);
            row.SetString(0, value);
            rows.Add(row);
        }

        SqlParameter parameter = new SqlParameter("@" + name, SqlDbType.Structured);
        parameter.TypeName = "[" + schema + "].[string_list]";

        // SqlClient refuses an empty record list; null sends an empty table.
        if (rows.Count > 0)
        {
            parameter.Value = rows;
        }
        else
        {
            parameter.Value = null;
        }

        command.Parameters.Add(parameter);
    }
}

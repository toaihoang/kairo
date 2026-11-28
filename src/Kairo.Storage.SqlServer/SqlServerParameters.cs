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

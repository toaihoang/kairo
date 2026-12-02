using Npgsql;
using NpgsqlTypes;

namespace Kairo.Storage.PostgreSql;

/// <summary>
/// Adds command parameters with an explicit PostgreSQL type. A null value still needs its type,
/// for example in "coalesce(@due_at, due_at)".
/// </summary>
internal static class PostgreSqlParameters
{
    public static void AddText(NpgsqlCommand command, string name, string? value)
    {
        Add(command, name, NpgsqlDbType.Text, value);
    }

    public static void AddTextArray(NpgsqlCommand command, string name, IReadOnlyCollection<string> values)
    {
        string[] array = values.ToArray();
        Add(command, name, NpgsqlDbType.Array | NpgsqlDbType.Text, array);
    }

    /// <summary>A text array whose items may be null.</summary>
    public static void AddNullableTextArray(NpgsqlCommand command, string name, string?[] values)
    {
        Add(command, name, NpgsqlDbType.Array | NpgsqlDbType.Text, values);
    }

    public static void AddIntegerArray(NpgsqlCommand command, string name, int[] values)
    {
        Add(command, name, NpgsqlDbType.Array | NpgsqlDbType.Integer, values);
    }

    public static void AddSmallIntArray(NpgsqlCommand command, string name, short[] values)
    {
        Add(command, name, NpgsqlDbType.Array | NpgsqlDbType.Smallint, values);
    }

    /// <summary>A timestamptz array whose items may be null; every time is converted to UTC, as in <see cref="AddTime"/>.</summary>
    public static void AddTimeArray(NpgsqlCommand command, string name, DateTimeOffset?[] values)
    {
        DateTimeOffset?[] utcValues = new DateTimeOffset?[values.Length];
        for (int index = 0; index < values.Length; index++)
        {
            DateTimeOffset? value = values[index];
            if (value.HasValue)
            {
                utcValues[index] = value.Value.ToUniversalTime();
            }
        }

        Add(command, name, NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, utcValues);
    }

    public static void AddInteger(NpgsqlCommand command, string name, int value)
    {
        Add(command, name, NpgsqlDbType.Integer, value);
    }

    public static void AddSmallInt(NpgsqlCommand command, string name, int value)
    {
        Add(command, name, NpgsqlDbType.Smallint, (short)value);
    }

    public static void AddNullableSmallInt(NpgsqlCommand command, string name, int? value)
    {
        object? boxed = null;
        if (value.HasValue)
        {
            boxed = (short)value.Value;
        }

        Add(command, name, NpgsqlDbType.Smallint, boxed);
    }

    public static void AddBoolean(NpgsqlCommand command, string name, bool value)
    {
        Add(command, name, NpgsqlDbType.Boolean, value);
    }

    /// <summary>timestamptz only accepts UTC values, so every time is converted first.</summary>
    public static void AddTime(NpgsqlCommand command, string name, DateTimeOffset? value)
    {
        object? utcValue = null;
        if (value.HasValue)
        {
            utcValue = value.Value.ToUniversalTime();
        }

        Add(command, name, NpgsqlDbType.TimestampTz, utcValue);
    }

    private static void Add(NpgsqlCommand command, string name, NpgsqlDbType type, object? value)
    {
        NpgsqlParameter parameter = new NpgsqlParameter(name, type);
        if (value is null)
        {
            parameter.Value = DBNull.Value;
        }
        else
        {
            parameter.Value = value;
        }

        command.Parameters.Add(parameter);
    }
}

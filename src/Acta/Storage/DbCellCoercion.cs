using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Acta;

/// <summary>
/// Provider-neutral <see cref="DbDataReader"/> cell readers used by the handlers and the generated binders. Each
/// method dispatches on <see cref="IDataRecord.GetFieldType"/> to read typed primitives without boxing across SQLite,
/// PostgreSQL, and SQL Server.
/// </summary>
internal static class DbCellCoercion
{
    /// <summary>
    /// Postgres/SQL Server return a DateTime; SQLite returns a long (epoch milliseconds).
    /// </summary>
    public static DateTime GetDateTimeUtc(this IDataRecord reader, int ordinal)
    {
        var type = reader.GetFieldType(ordinal);
        if (type == typeof(long))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(ordinal)).UtcDateTime;
        }

        if (type == typeof(DateTime))
        {
            return DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);
        }

        return ToUtc(reader.GetValue(ordinal));
    }

    /// <summary>
    /// The single DB-value -&gt; UTC rule: Postgres/SQL Server return a UTC DateTime (kind Unspecified), SQLite
    /// returns epoch milliseconds as a long, and both come back as a Utc-kind DateTime.
    /// </summary>
    public static DateTime ToUtc(object raw) =>
        raw switch
        {
            long ms => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime,
            DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            _ => DateTime.SpecifyKind(Convert.ToDateTime(raw, CultureInfo.InvariantCulture), DateTimeKind.Utc),
        };

    /// <summary>Postgres/SQL Server return bool; SQLite stores 0/1 as INTEGER (long).</summary>
    public static bool GetBooleanCell(this IDataRecord r, int ordinal)
    {
        var type = r.GetFieldType(ordinal);
        if (type == typeof(bool))
        {
            return r.GetBoolean(ordinal);
        }

        if (type == typeof(long))
        {
            return r.GetInt64(ordinal) != 0;
        }

        if (type == typeof(int))
        {
            return r.GetInt32(ordinal) != 0;
        }

        if (type == typeof(short))
        {
            return r.GetInt16(ordinal) != 0;
        }

        if (type == typeof(byte))
        {
            return r.GetByte(ordinal) != 0;
        }

        return Convert.ToBoolean(r.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// SqlServer code columns are tinyint (byte); Postgres are smallint (short); SQLite are INTEGER (long).
    /// </summary>
    public static byte GetByteFromNumeric(this IDataRecord r, int ordinal)
    {
        var type = r.GetFieldType(ordinal);
        if (type == typeof(byte))
        {
            return r.GetByte(ordinal);
        }

        if (type == typeof(short))
        {
            return checked((byte)r.GetInt16(ordinal));
        }

        if (type == typeof(int))
        {
            return checked((byte)r.GetInt32(ordinal));
        }

        if (type == typeof(long))
        {
            return checked((byte)r.GetInt64(ordinal));
        }

        return r.GetValue(ordinal) switch
        {
            byte b => b,
            short s => checked((byte)s),
            int i => checked((byte)i),
            long l => checked((byte)l),
            object o => Convert.ToByte(o, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>Postgres/SQL Server return int; SQLite returns INTEGER (long).</summary>
    public static int GetInt32Cell(this IDataRecord r, int ordinal)
    {
        var type = r.GetFieldType(ordinal);
        if (type == typeof(int))
        {
            return r.GetInt32(ordinal);
        }

        if (type == typeof(long))
        {
            return checked((int)r.GetInt64(ordinal));
        }

        if (type == typeof(short))
        {
            return r.GetInt16(ordinal);
        }

        if (type == typeof(byte))
        {
            return r.GetByte(ordinal);
        }

        return Convert.ToInt32(r.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    /// <summary>SQLite/Postgres/SQL Server bigint returns long; SQL Server COUNT(*) returns int.</summary>
    public static long GetInt64Cell(this IDataRecord r, int ordinal)
    {
        var type = r.GetFieldType(ordinal);
        if (type == typeof(long))
        {
            return r.GetInt64(ordinal);
        }

        if (type == typeof(int))
        {
            return r.GetInt32(ordinal);
        }

        if (type == typeof(short))
        {
            return r.GetInt16(ordinal);
        }

        if (type == typeof(byte))
        {
            return r.GetByte(ordinal);
        }

        return Convert.ToInt64(r.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads the trailing opt-in total of a single-trip list read: advances past the page rows to the
    /// second result set and returns its lone cell as a long, or null when the total was not requested
    /// (the <c>CASE</c> guard yields NULL) or no count row is present. COUNT(*) is bigint on
    /// SQLite/Postgres but int on SQL Server, so the value is coerced either way.
    /// </summary>
    public static async Task<long?> ReadOptionalTotalAsync(DbDataReader reader, CancellationToken ct)
    {
        await reader.NextResultAsync(ct);
        return await reader.ReadAsync(ct) && !await reader.IsDBNullAsync(0, ct) ? reader.GetInt64Cell(0) : null;
    }
}

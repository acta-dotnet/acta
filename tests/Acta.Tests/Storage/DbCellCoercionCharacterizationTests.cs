using System.Data;
using Xunit;

namespace Acta.Tests.Storage;

public sealed class DbCellCoercionCharacterizationTests
{
    // SQLite stores an instant as epoch milliseconds; it reads back as the same instant, Utc-kind.
    [Fact]
    public void ToUtc_from_sqlite_epoch_millis_is_utc_kind()
    {
        var dt = DbCellCoercion.ToUtc(1_700_000_000_000L);

        Assert.Equal(DateTimeKind.Utc, dt.Kind);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000L).UtcDateTime, dt);
    }

    [Fact]
    public void Typed_cell_readers_handle_sqlite_postgres_and_sql_server_column_types()
    {
        var table = new DataTable();
        table.Columns.Add("b_bool", typeof(bool));
        table.Columns.Add("b_long", typeof(long));
        table.Columns.Add("code_byte", typeof(byte));
        table.Columns.Add("code_short", typeof(short));
        table.Columns.Add("code_long", typeof(long));
        table.Columns.Add("i_int", typeof(int));
        table.Columns.Add("i_long", typeof(long));
        table.Columns.Add("l_long", typeof(long));
        table.Columns.Add("l_int", typeof(int));
        table.Columns.Add("dt_raw", typeof(DateTime));
        table.Columns.Add("dt_ms", typeof(long));

        var utc = new DateTime(2026, 12, 6, 12, 30, 0, DateTimeKind.Unspecified);
        var ms = new DateTimeOffset(2026, 12, 6, 12, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        table.Rows.Add(true, 1L, (byte)7, (short)12, 19L, 42, 99L, 1_000_000_000_000L, 55, utc, ms);

        using var reader = table.CreateDataReader();
        Assert.True(reader.Read());
        Assert.True(reader.GetBooleanCell(0));
        Assert.True(reader.GetBooleanCell(1));
        Assert.Equal((byte)7, reader.GetByteFromNumeric(2));
        Assert.Equal((byte)12, reader.GetByteFromNumeric(3));
        Assert.Equal((byte)19, reader.GetByteFromNumeric(4));
        Assert.Equal(42, reader.GetInt32Cell(5));
        Assert.Equal(99, reader.GetInt32Cell(6));
        Assert.Equal(1_000_000_000_000L, reader.GetInt64Cell(7));
        Assert.Equal(55L, reader.GetInt64Cell(8));
        Assert.Equal(DateTimeKind.Utc, reader.GetDateTimeUtc(9).Kind);
        Assert.Equal(DateTime.SpecifyKind(utc, DateTimeKind.Utc), reader.GetDateTimeUtc(9));
        Assert.Equal(DateTime.SpecifyKind(utc, DateTimeKind.Utc), reader.GetDateTimeUtc(10));
    }
}

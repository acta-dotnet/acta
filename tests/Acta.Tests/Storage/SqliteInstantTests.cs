using Acta.Sqlite;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>SQLite stores an instant as Unix milliseconds, cut toward zero, and every stored value reads back.</summary>
public sealed class SqliteInstantTests
{
    [Fact]
    public void The_largest_instant_stores_a_value_that_reads_back()
    {
        var stored = SqliteDialect.ToUnixMs(DateTime.MaxValue);

        var read = DateTimeOffset.FromUnixTimeMilliseconds(stored).UtcDateTime;

        Assert.Equal(
            new DateTime(DateTime.MaxValue.Ticks - DateTime.MaxValue.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
            read
        );
    }

    [Fact]
    public void The_smallest_instant_stores_a_value_that_reads_back()
    {
        var read = DateTimeOffset.FromUnixTimeMilliseconds(SqliteDialect.ToUnixMs(DateTime.MinValue)).UtcDateTime;

        Assert.Equal(DateTime.MinValue, read);
    }

    [Fact]
    public void A_fraction_of_a_millisecond_is_cut_toward_zero()
    {
        var after = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1234 * TimeSpan.TicksPerMillisecond + 5000);
        var before = new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(500 * TimeSpan.TicksPerMillisecond + 5000);

        Assert.Equal(new DateTimeOffset(2026, 6, 1, 0, 0, 1, TimeSpan.Zero).ToUnixTimeMilliseconds() + 234, SqliteDialect.ToUnixMs(after));
        Assert.Equal(-499, SqliteDialect.ToUnixMs(before));
    }
}

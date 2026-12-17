using Acta.AspNetCore;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>A timestamp in a query string is ISO-8601, read as UTC, or the request is a 400.</summary>
public sealed class QueryReaderTests
{
    private static DateTime? Read(string raw)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?at=" + raw);
        return QueryReader.Bind(http.Request, query => query.DateTime("at"));
    }

    [Theory]
    [InlineData("2026-12-11", "2026-12-11T00:00:00.0000000Z")]
    [InlineData("2026-12-11T10:30Z", "2026-12-11T10:30:00.0000000Z")]
    [InlineData("2026-12-11T10:30:05", "2026-12-11T10:30:05.0000000Z")]
    [InlineData("2026-12-11T10:30:05.123Z", "2026-12-11T10:30:05.1230000Z")]
    [InlineData("2026-12-11T10:30:05.1234567Z", "2026-12-11T10:30:05.1234567Z")]
    // A clock that counts nanoseconds writes eight or nine digits, as Go's and Java's do; the instant keeps seven.
    [InlineData("2026-12-11T10:30:05.12345678Z", "2026-12-11T10:30:05.1234567Z")]
    [InlineData("2026-12-11T10:30:05.123456789Z", "2026-12-11T10:30:05.1234567Z")]
    [InlineData("2026-12-11T10:30:05.123456789%2B01:00", "2026-12-11T09:30:05.1234567Z")]
    [InlineData("2026-12-11T10:30:05%2B01:00", "2026-12-11T09:30:05.0000000Z")]
    [InlineData("2026-12-11T10:30:05-05:00", "2026-12-11T15:30:05.0000000Z")]
    public void An_iso_8601_timestamp_is_read_as_utc(string raw, string expected)
    {
        var read = Read(raw);

        Assert.Equal(DateTimeKind.Utc, read!.Value.Kind);
        Assert.Equal(expected, read.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void An_absent_timestamp_is_no_filter() => Assert.Null(Read(""));

    // Each of these parsed before, as some date: 11.12.2026 as 12 November.
    [Theory]
    [InlineData("11.12.2026")]
    [InlineData("12/11/2026")]
    [InlineData("Dec%2011%202026")]
    [InlineData("2026-12-11%2010:30")]
    [InlineData("10:30")]
    [InlineData("2026-12")]
    [InlineData("2026-12-11T10:30:05.1234567890Z")]
    public void Any_other_form_is_refused_by_name(string raw)
    {
        var refusal = Assert.Throws<InvalidQueryException>(() => Read(raw));
        Assert.Equal("Query parameter 'at' is not a valid ISO-8601 timestamp.", refusal.Message);
    }
}

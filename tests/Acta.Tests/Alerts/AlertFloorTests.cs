using Xunit;

namespace Acta.Tests.Alerts;

public sealed class AlertFloorTests
{
    private static readonly DateTime Stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Floor_compares_timestamps_before_ids_and_keeps_the_oldest_skip_above_it()
    {
        var skips = new PoisonAlertEvent[]
        {
            new(1, 101, Stamp.AddSeconds(1).Ticks, 1),
            new(900, 102, Stamp.Ticks, 1),
            new(800, 103, Stamp.Ticks, 1),
        };
        var response = new GetAlertFloorResponse(true, new AlertsCursor(Stamp.AddSeconds(2).Ticks, 1, 2), skips);

        Assert.Equal((Stamp, 1L, 799L), response.Floor(DateTime.UtcNow));
    }

    [Fact]
    public void Floor_compares_execution_numbers_before_ids_at_one_stamp()
    {
        // The earlier attempt holds the floor whatever its id: the cursor read the later attempt, under a lower id.
        var response = new GetAlertFloorResponse(
            true,
            new AlertsCursor(Stamp.Ticks, 2, 5),
            [new PoisonAlertEvent(900, 101, Stamp.Ticks, 1)]
        );

        Assert.Equal((Stamp, 1L, 899L), response.Floor(DateTime.UtcNow));
    }

    [Theory]
    [InlineData(-1, 1, 900)]
    [InlineData(0, 0, 5)]
    [InlineData(0, 1, 5)]
    public void A_cursor_before_the_oldest_skip_stays_the_floor(int seconds, long executionNumber, long id)
    {
        var cursor = new AlertsCursor(Stamp.AddSeconds(seconds).Ticks, executionNumber, id);
        var response = new GetAlertFloorResponse(true, cursor, [new PoisonAlertEvent(10, 101, Stamp.Ticks, 1)]);

        Assert.Equal((cursor.Utc, executionNumber, id), response.Floor(DateTime.UtcNow));
    }

    [Fact]
    public void A_namespace_without_a_slot_uses_the_cutoff_and_maximum_position()
    {
        var response = new GetAlertFloorResponse(false, new AlertsCursor(0, 0, 0), []);

        Assert.Equal((Stamp, long.MaxValue, long.MaxValue), response.Floor(Stamp));
    }

    [Fact]
    public void Skip_record_round_trips_the_event_position_and_job()
    {
        var skip = new PoisonAlertEvent(42, 123, Stamp.Ticks, 3);

        Assert.Equal(skip, PoisonAlertEvent.Parse(skip.VariableName, skip.Record("ns", "invalid-event", "ArgumentException", "staged")));
        Assert.Null(PoisonAlertEvent.Parse("other-42", skip.Record("ns", "invalid-event", "ArgumentException", "staged")));
        Assert.Null(PoisonAlertEvent.Parse(skip.VariableName, "unreadable"));
    }

    // A detail that carries the field's text is not a field.
    [Theory]
    [InlineData("staged")]
    [InlineData("channel 'x;executionNumber=99;' is not a name")]
    public void A_skip_record_without_an_execution_number_reads_execution_zero(string detail)
    {
        var record =
            $"namespace=ns;eventId=42;jobId=123;ticks={Stamp.Ticks};reason=invalid-event;exception=ArgumentException;detail={detail}";

        Assert.Equal(new PoisonAlertEvent(42, 123, Stamp.Ticks, 0), PoisonAlertEvent.Parse("alerts-skip-42", record));
    }
}

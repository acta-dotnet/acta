using Xunit;

namespace Acta.Tests.Alerts;

public sealed class AlertFloorTests
{
    private static readonly DateTime Stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Floor_is_the_oldest_skip_when_one_is_older_than_the_cursor()
    {
        var skips = new PoisonAlertEvent[] { new(1, 101, Stamp.AddSeconds(1).Ticks, 1), new(900, 102, Stamp.Ticks, 1) };
        var response = new GetAlertFloorResponse(true, new AlertsCursor(Stamp.AddSeconds(2).Ticks, 1, 2), skips);

        Assert.Equal(Stamp, response.Floor(DateTime.UtcNow));
    }

    [Fact]
    public void A_cursor_before_the_oldest_skip_stays_the_floor()
    {
        var cursor = new AlertsCursor(Stamp.AddSeconds(-1).Ticks, 1, 900);
        var response = new GetAlertFloorResponse(true, cursor, [new PoisonAlertEvent(10, 101, Stamp.Ticks, 1)]);

        Assert.Equal(cursor.Utc, response.Floor(DateTime.UtcNow));
    }

    [Fact]
    public void A_namespace_without_a_slot_uses_the_cutoff()
    {
        var response = new GetAlertFloorResponse(false, new AlertsCursor(0, 0, 0), []);

        Assert.Equal(Stamp, response.Floor(Stamp));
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
    [InlineData("x;executionNumber=99;reason=again")]
    public void A_skip_record_without_an_execution_number_reads_execution_zero(string detail)
    {
        var record =
            $"namespace=ns;eventId=42;jobId=123;ticks={Stamp.Ticks};reason=invalid-event;exception=ArgumentException;detail={detail}";

        Assert.Equal(new PoisonAlertEvent(42, 123, Stamp.Ticks, 0), PoisonAlertEvent.Parse("alerts-skip-42", record));
    }

    [Fact]
    public void CursorFloor_ignores_poison_skips_and_ProtectedJobIdsJson_deduplicates_job_ids()
    {
        var cursor = new AlertsCursor(Stamp.AddDays(5).Ticks, 1, 9);
        var skips = new PoisonAlertEvent[]
        {
            new(1, 101, Stamp.Ticks, 1),
            new(2, 101, Stamp.AddSeconds(1).Ticks, 2),
            new(3, 202, Stamp.AddSeconds(2).Ticks, 1),
        };
        var withPoison = new GetAlertFloorResponse(true, cursor, skips);
        var withoutPoison = new GetAlertFloorResponse(true, cursor, []);
        var withoutSlot = new GetAlertFloorResponse(false, new AlertsCursor(0, 0, 0), []);

        Assert.Equal(cursor.Utc, withPoison.CursorFloor(Stamp.AddDays(10)));
        Assert.Equal("[{\"job_id\":101},{\"job_id\":202}]", withPoison.ProtectedJobIdsJson());
        Assert.Null(withoutPoison.ProtectedJobIdsJson());
        Assert.Equal(Stamp.AddDays(10), withoutSlot.CursorFloor(Stamp.AddDays(10)));
    }
}

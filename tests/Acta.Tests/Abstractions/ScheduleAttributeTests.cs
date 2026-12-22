using Xunit;

namespace Acta.Tests.Abstractions;

/// <summary>
/// A <c>[Schedule]</c> that names no misfire strategy catches up once, which is also what the generator writes for it
/// and what every other way of declaring a schedule defaults to.
/// </summary>
public sealed class ScheduleAttributeTests
{
    [Fact]
    public void Misfire_defaults_to_catch_up_once_when_unset()
    {
        var attr = new ScheduleAttribute("nightly", "PT5M");
        Assert.Equal(MisfireStrategy.CatchUpOnce, attr.MisfireStrategy);
    }

    [Fact]
    public void Every_way_of_declaring_a_schedule_has_the_attributes_misfire_default()
    {
        var declared = new ScheduleAttribute("nightly", "PT5M").MisfireStrategy;

        Assert.Equal(declared, new ScheduleOptions().MisfireStrategy);
        Assert.Equal(declared, new DynamicScheduleOptions().MisfireStrategy);
        Assert.Equal(declared, new UpsertScheduleRequest(Expression: "PT5M").MisfireStrategy);
        Assert.Equal(declared, new CliScheduleOptions().MisfireStrategy);

        Assert.True(CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "PT5M"], out var cli, out var error), error);
        Assert.Equal(declared, cli.Schedule!.MisfireStrategy);
    }

    [Fact]
    public void Time_zone_defaults_to_UTC_when_unset()
    {
        var attr = new ScheduleAttribute("nightly", "0 0 * * *");
        Assert.Equal("UTC", attr.TimeZoneId);
    }
}

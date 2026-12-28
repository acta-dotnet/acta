using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// Pure next-run forecasting via <see cref="NextOccurrenceCalculator.Walk"/>, the engine behind
/// <c>ISchedules.PreviewAsync</c>, with no DB and no ambient clock: a zoned cron walk keeps
/// its wall-clock meaning across a DST spring-forward boundary, an ISO interval walk is evenly
/// spaced, the requested count is clamped to [1, 50], and an unsatisfiable expression yields no
/// occurrences at all.
/// </summary>
public sealed class SchedulePreviewTests
{
    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void Cron_walk_yields_ten_correct_instants_across_the_spring_forward_boundary()
    {
        // "0 9 * * *" in Europe/Ljubljana: 09:00 local is 08:00Z under CET (UTC+1, through 2026-03-28)
        // and 07:00Z under CEST (UTC+2, from 2026-03-29, the last Sunday of March, the documented
        // Ljubljana spring-forward switch). The walk crosses that boundary: instant 5 -> 6 advances by
        // only 23 hours instead of the usual 24, which is the DST evidence this test is pinned on.
        var runs = NativeSchedule.Walk("0 9 * * *", "Europe/Ljubljana", ScheduleExpressionKind.Cron, Utc(2026, 3, 24), 10);

        Assert.Equal(
            [
                Utc(2026, 3, 24, 8),
                Utc(2026, 3, 25, 8),
                Utc(2026, 3, 26, 8),
                Utc(2026, 3, 27, 8),
                Utc(2026, 3, 28, 8),
                Utc(2026, 3, 29, 7), // spring-forward: local 09:00 is now only 2 hours ahead of UTC
                Utc(2026, 3, 30, 7),
                Utc(2026, 3, 31, 7),
                Utc(2026, 4, 1, 7),
                Utc(2026, 4, 2, 7),
            ],
            runs
        );
    }

    [Fact]
    public void Iso_interval_walk_is_evenly_spaced()
    {
        var start = Utc(2026, 1, 1);
        var runs = NativeSchedule.Walk("PT1H", null, ScheduleExpressionKind.Interval, start, 5);

        Assert.Equal([start.AddHours(1), start.AddHours(2), start.AddHours(3), start.AddHours(4), start.AddHours(5)], runs);
    }

    [Fact]
    public void Count_clamps_at_fifty_and_floors_at_one()
    {
        var start = Utc(2026, 1, 1);

        var tooMany = NativeSchedule.Walk("PT1M", null, ScheduleExpressionKind.Interval, start, 500);
        var tooFew = NativeSchedule.Walk("PT1M", null, ScheduleExpressionKind.Interval, start, 0);
        var negative = NativeSchedule.Walk("PT1M", null, ScheduleExpressionKind.Interval, start, -5);

        Assert.Equal(50, tooMany.Count);
        Assert.Equal(start.AddMinutes(50), tooMany[^1]);
        Assert.Single(tooFew);
        Assert.Single(negative);
    }

    [Fact]
    public void Exhausted_expression_yields_an_empty_list()
    {
        // "0 0 30 2 *" (Feb 30) can never be satisfied: the same canonical unsatisfiable example
        // documented on NextOccurrenceCalculator.Next.
        var runs = NativeSchedule.Walk("0 0 30 2 *", null, ScheduleExpressionKind.Cron, Utc(2026, 1, 1), 10);

        Assert.Empty(runs);
    }

    /// <summary>
    /// Where the host's zone data changes a zone's offset at a year's end, the cron library answers the instant it was
    /// asked to pass, and the walk refuses it as the admitter does. Zone data without such a change walks on, so the walk
    /// either rises or refuses, whatever the host.
    /// </summary>
    [Theory]
    [InlineData("0 * * * *", "Europe/Volgograd", 2018, 20, 30)]
    [InlineData("0 0 * * *", "Africa/Sao_Tome", 2018, 22, 0)]
    [InlineData("0 0 1 1 *", "Pacific/Apia", 2011, 0, 0)]
    public void A_walk_never_repeats_an_instant_nor_answers_one_at_or_before_its_start(
        string cron,
        string zone,
        int year,
        int hour,
        int minute
    )
    {
        var from = Utc(year, 12, 31, hour, minute);
        IReadOnlyList<DateTime> walked;
        try
        {
            walked = NativeSchedule.Walk(cron, zone, ScheduleExpressionKind.Cron, from, 3);
        }
        catch (InvalidOperationException refused)
        {
            Assert.Contains("an occurrence must advance", refused.Message, StringComparison.Ordinal);
            return;
        }

        Assert.Equal(3, walked.Count);
        Assert.All(walked.Zip(walked.Prepend(from)), pair => Assert.True(pair.First > pair.Second));
    }
}

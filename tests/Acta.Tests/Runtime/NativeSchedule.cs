namespace Acta.Tests.Runtime;

/// <summary>
/// The calculator's answers for a cron or interval timing with no calendars, which needs no catalog: a timing stated
/// as its expression, zone, and kind.
/// </summary>
internal static class NativeSchedule
{
    public static DateTime? Next(string expression, string? timeZone, ScheduleExpressionKindCode kind, DateTime afterUtc) =>
        NextOccurrenceCalculator.Next(Source(expression, timeZone, kind), afterUtc);

    public static DateTime? FirstAfter(
        string expression,
        string? timeZone,
        ScheduleExpressionKindCode kind,
        DateTime anchorUtc,
        DateTime nowUtc
    ) => NextOccurrenceCalculator.FirstAfter(Source(expression, timeZone, kind), anchorUtc, nowUtc);

    public static IReadOnlyList<DateTime> Walk(
        string expression,
        string? timeZone,
        ScheduleExpressionKindCode kind,
        DateTime fromUtc,
        int count
    ) => NextOccurrenceCalculator.Walk(Source(expression, timeZone, kind), fromUtc, count);

    private static ScheduleSource Source(string expression, string? timeZone, ScheduleExpressionKindCode kind) =>
        new(new ScheduleTiming(expression, kind, timeZone, null), null, null);
}

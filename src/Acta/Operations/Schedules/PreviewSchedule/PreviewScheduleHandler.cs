namespace Acta;

/// <summary>
/// Walks the schedule's source from the instant the query gives, else from the database clock; no SQL of its own. A
/// calendar it names is read from the catalog.
/// </summary>
internal sealed class PreviewScheduleHandler(GetScheduleTargetHandler getScheduleTarget, CalendarsOperations calendars)
{
    public async Task<PreviewScheduleResponse?> HandleAsync(PreviewScheduleQuery query, CancellationToken ct)
    {
        if (await getScheduleTarget.HandleAsync(new GetScheduleTargetQuery(query.Schedule), ct) is not { } target)
        {
            return null;
        }

        var t = target.Timing;
        var source = await calendars.SourceAsync(target.NamespaceId, t, ct);
        var from = query.FromUtc ?? target.NowUtc;
        var nextOccurrences = ScheduleEvaluator.Preview(() => NextOccurrenceCalculator.Walk(source, from, query.Count));
        return new PreviewScheduleResponse(t.Expression, t.TimeZoneId ?? "UTC", nextOccurrences);
    }
}

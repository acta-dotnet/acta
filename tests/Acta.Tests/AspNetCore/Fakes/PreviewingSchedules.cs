namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>The staged schedules with the preview from an instant, which the shared fake leaves out, and a record of both previews.</summary>
internal sealed class PreviewingSchedules : FakeSchedules, ISchedules
{
    public PreviewingSchedules()
    {
        _staged = Preview;
        Preview = (schedule, count, ct) => Record(schedule, null, count, ct);
    }

    public List<(ScheduleLookup Schedule, DateTimeOffset? FromUtc, int Count)> Previews { get; } = [];

    private readonly Func<ScheduleLookup, int, CancellationToken, Task<PreviewScheduleResponse?>> _staged;

    private Task<PreviewScheduleResponse?> Record(ScheduleLookup schedule, DateTimeOffset? fromUtc, int count, CancellationToken ct)
    {
        Previews.Add((schedule, fromUtc, count));
        return _staged(schedule, count, ct);
    }

    Task<PreviewScheduleResponse?> ISchedules.PreviewFromAsync(
        ScheduleLookup schedule,
        DateTimeOffset fromUtc,
        int count,
        CancellationToken ct
    ) => Record(schedule, fromUtc, count, ct);
}

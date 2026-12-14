namespace Acta;

/// <summary>
/// Health counters for the ledger, or for one namespace when the request names one, computed on the database clock in one call.
/// executingCount can exceed executorCapacity, because a finished job stays counted until its completion is written.
/// </summary>
public sealed class GetOverviewResponse
{
    /// <summary>How many jobs are ready to be claimed.</summary>
    public long ReadyCount { get; init; }

    /// <summary>How long the oldest ready job has waited, in seconds; null when none is ready.</summary>
    public long? OldestReadyAgeSeconds { get; init; }

    /// <summary>How many jobs a worker has claimed, including finished ones whose completion is still being written.</summary>
    public long ExecutingCount { get; init; }

    /// <summary>How many jobs are in the failed status.</summary>
    public long FailedCount { get; init; }

    /// <summary>How many alerts are unresolved.</summary>
    public long UnresolvedAlertCount { get; init; }

    /// <summary>How many unresolved alerts are critical.</summary>
    public long UnresolvedCriticalAlertCount { get; init; }

    /// <summary>How many workers are marked dead.</summary>
    public long DeadWorkerCount { get; init; }

    /// <summary>How many workers have stopped sending heartbeats without being marked dead.</summary>
    public long StaleWorkerCount { get; init; }

    /// <summary>How many active schedules of definitions that are not retired have their next occurrence due within the window, overdue ones included; the window is one hour on the HTTP read.</summary>
    public long DueSoonScheduleCount { get; init; }

    /// <summary>How many jobs the live workers can run at once, in total.</summary>
    public long ExecutorCapacity { get; init; }

    /// <summary>How far the most overdue schedule is behind, in seconds, leaving out one that waits for its own jobs to finish; null when none is overdue.</summary>
    public long? ScheduleLagSeconds { get; init; }

    public GetOverviewResponse(
        long ReadyCount,
        long? OldestReadyAgeSeconds,
        long ExecutingCount,
        long FailedCount,
        long UnresolvedAlertCount,
        long UnresolvedCriticalAlertCount,
        long DeadWorkerCount,
        long StaleWorkerCount,
        long DueSoonScheduleCount,
        long ExecutorCapacity,
        long? ScheduleLagSeconds
    )
    {
        this.ReadyCount = ReadyCount;
        this.OldestReadyAgeSeconds = OldestReadyAgeSeconds;
        this.ExecutingCount = ExecutingCount;
        this.FailedCount = FailedCount;
        this.UnresolvedAlertCount = UnresolvedAlertCount;
        this.UnresolvedCriticalAlertCount = UnresolvedCriticalAlertCount;
        this.DeadWorkerCount = DeadWorkerCount;
        this.StaleWorkerCount = StaleWorkerCount;
        this.DueSoonScheduleCount = DueSoonScheduleCount;
        this.ExecutorCapacity = ExecutorCapacity;
        this.ScheduleLagSeconds = ScheduleLagSeconds;
    }
}

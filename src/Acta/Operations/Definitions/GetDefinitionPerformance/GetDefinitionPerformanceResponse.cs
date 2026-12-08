namespace Acta;

/// <summary>
/// How long a definition's executions took and waited to be claimed over a range, and how many failed, from the events
/// the ledger still holds. It counts an execution that ended in success or failure and was recorded; a yielded or
/// orphaned one is not counted. A duration is one handler invocation as its worker timed it and a wait the time it sat
/// due, each truncated to two significant figures.
/// </summary>
public sealed class GetDefinitionPerformanceResponse
{
    /// <summary>The range's start, inclusive, truncated to the millisecond.</summary>
    public DateTime FromUtc { get; init; }

    /// <summary>The range's end, exclusive, truncated to the millisecond.</summary>
    public DateTime ToUtc { get; init; }

    /// <summary>The length of one interval in seconds.</summary>
    public int IntervalSeconds { get; init; }

    /// <summary>Whether the read reached its limit of 500,000 executions. It then counted only the newest ones, back to oldestAtUtc, and an interval that starts at or before oldestAtUtc is cut short or was not read, which its counts do not say. A range that holds exactly the limit sets it too.</summary>
    public bool ExecutionsHasMore { get; init; }

    /// <summary>When the oldest execution counted finished; null when none was counted.</summary>
    public DateTime? OldestAtUtc { get; init; }

    /// <summary>The succeeded executions of the whole range.</summary>
    public GetDefinitionPerformanceExecutions Succeeded { get; init; }

    /// <summary>The failed executions of the whole range, whether or not the job ran again.</summary>
    public GetDefinitionPerformanceExecutions Failed { get; init; }

    /// <summary>The succeeded executions by duration, from the first bin that holds one to the last, empty bins between them included; at most 94.</summary>
    public IReadOnlyList<GetDefinitionPerformanceBin> SucceededBins { get; init; }

    /// <summary>The failed executions by duration, from the first bin that holds one to the last, empty bins between them included; at most 94.</summary>
    public IReadOnlyList<GetDefinitionPerformanceBin> FailedBins { get; init; }

    /// <summary>The succeeded executions that recorded a wait, by wait, from the first bin that holds one to the last, empty bins between them included; at most 94.</summary>
    public IReadOnlyList<GetDefinitionPerformanceBin> SucceededWaitBins { get; init; }

    /// <summary>The failed executions that recorded a wait, by wait, from the first bin that holds one to the last, empty bins between them included; at most 94.</summary>
    public IReadOnlyList<GetDefinitionPerformanceBin> FailedWaitBins { get; init; }

    /// <summary>Every interval of the range, oldest first, at most 60.</summary>
    public IReadOnlyList<GetDefinitionPerformanceInterval> Intervals { get; init; }

    public GetDefinitionPerformanceResponse(
        DateTime FromUtc,
        DateTime ToUtc,
        int IntervalSeconds,
        bool ExecutionsHasMore,
        DateTime? OldestAtUtc,
        GetDefinitionPerformanceExecutions Succeeded,
        GetDefinitionPerformanceExecutions Failed,
        IReadOnlyList<GetDefinitionPerformanceBin> SucceededBins,
        IReadOnlyList<GetDefinitionPerformanceBin> FailedBins,
        IReadOnlyList<GetDefinitionPerformanceBin> SucceededWaitBins,
        IReadOnlyList<GetDefinitionPerformanceBin> FailedWaitBins,
        IReadOnlyList<GetDefinitionPerformanceInterval> Intervals
    )
    {
        this.FromUtc = FromUtc;
        this.ToUtc = ToUtc;
        this.IntervalSeconds = IntervalSeconds;
        this.ExecutionsHasMore = ExecutionsHasMore;
        this.OldestAtUtc = OldestAtUtc;
        this.Succeeded = Succeeded;
        this.Failed = Failed;
        this.SucceededBins = SucceededBins;
        this.FailedBins = FailedBins;
        this.SucceededWaitBins = SucceededWaitBins;
        this.FailedWaitBins = FailedWaitBins;
        this.Intervals = Intervals;
    }
}

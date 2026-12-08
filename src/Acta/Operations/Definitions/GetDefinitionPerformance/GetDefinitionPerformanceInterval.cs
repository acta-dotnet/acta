namespace Acta;

/// <summary>One interval of the range, with the executions that finished in it.</summary>
public sealed class GetDefinitionPerformanceInterval
{
    /// <summary>The interval's start, inclusive; it ends where the next one starts, or at the range's toUtc.</summary>
    public DateTime StartAtUtc { get; init; }

    /// <summary>The succeeded executions that finished in the interval.</summary>
    public GetDefinitionPerformanceExecutions Succeeded { get; init; }

    /// <summary>The failed executions that finished in the interval.</summary>
    public GetDefinitionPerformanceExecutions Failed { get; init; }

    public GetDefinitionPerformanceInterval(
        DateTime StartAtUtc,
        GetDefinitionPerformanceExecutions Succeeded,
        GetDefinitionPerformanceExecutions Failed
    )
    {
        this.StartAtUtc = StartAtUtc;
        this.Succeeded = Succeeded;
        this.Failed = Failed;
    }
}

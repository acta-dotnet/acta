namespace Acta;

/// <summary>The durable wait the focused Job is blocked on: a signal, child, or timer, and its due instant.</summary>
public sealed class GetJobLineageMapWait
{
    /// <summary>What the job waits on: a signal, a child, or a timer.</summary>
    public CheckpointKindCode Kind { get; init; }

    /// <summary>The name of the signal, child, or timer the job waits on, as the handler named it; for a child the parent gave no name, or one since purged, the wait's own name, sys.child. and the child's ref as 32 hex digits.</summary>
    public string Name { get; init; }

    /// <summary>When the wait times out or the timer is due, in UTC; null for a wait without a bound.</summary>
    public DateTime? DueAtUtc { get; init; }

    /// <summary>The ref of the child a child wait waits on; null for any other wait, or once the child is purged.</summary>
    public JobRef? ChildJobRef { get; init; }

    /// <summary>The name the parent gave that child, the call's name or {map}/{key}; null where childJobRef is, and for a child the parent gave no name.</summary>
    public string? ChildName { get; init; }

    public GetJobLineageMapWait(
        CheckpointKindCode Kind,
        string Name,
        DateTime? DueAtUtc,
        JobRef? ChildJobRef = null,
        string? ChildName = null
    )
    {
        this.Kind = Kind;
        this.Name = Name;
        this.DueAtUtc = DueAtUtc;
        this.ChildJobRef = ChildJobRef;
        this.ChildName = ChildName;
    }
}

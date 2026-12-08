namespace Acta;

/// <summary>One outbox relay source: the namespace's relay job, and the figures of its last successful pass.</summary>
public sealed class ListOutboxSourcesItem
{
    /// <summary>The namespace whose outbox relay this is.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The ref of the permanent job that runs the namespace's outbox relay.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>When the relay last finished a successful pass, in UTC; null until its first.</summary>
    public DateTime? LastTickAtUtc { get; init; }

    /// <summary>How many rows are still waiting to be relayed; null until the first successful pass.</summary>
    public long? Backlog { get; init; }

    /// <summary>How many rows the relay has quarantined; null until the first successful pass.</summary>
    public long? QuarantineTotal { get; init; }

    /// <summary>Whether this process relays the source.</summary>
    public bool IsLocal { get; init; }

    public ListOutboxSourcesItem(
        string JobNamespace,
        JobRef JobRef,
        DateTime? LastTickAtUtc,
        long? Backlog,
        long? QuarantineTotal,
        bool IsLocal
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobRef = JobRef;
        this.LastTickAtUtc = LastTickAtUtc;
        this.Backlog = Backlog;
        this.QuarantineTotal = QuarantineTotal;
        this.IsLocal = IsLocal;
    }
}

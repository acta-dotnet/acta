using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// A plain-English explanation of a job's current state: where the work is, why it is there, and what an operator can do next, built from
/// the same rows a query would read.
/// </summary>
public sealed class ExplainJobResponse
{
    /// <summary>The job's internal id; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>The job's ref; on a named ledger, its address.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>The namespace of the job's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the job's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The job's status.</summary>
    public JobStatusCode Status { get; init; }

    /// <summary>What the job's status means, in a sentence.</summary>
    public string StatusMeaning { get; init; }

    /// <summary>A one-sentence summary of where the job is and why.</summary>
    public string Headline { get; init; }

    /// <summary>The wait the job is parked on, a sleep's timer included; null when it is not waiting.</summary>
    public ExplainJobWait? ActiveWait { get; init; }

    /// <summary>The lease on the job; null when no worker holds one.</summary>
    public ExplainJobLease? Lease { get; init; }

    /// <summary>The worker that last ran the job: its ref, with its deployment version when one is recorded, such as wrk_... (version 1.4.0); null once retention removed the worker.</summary>
    public string? LastExecutedBy { get; init; }

    /// <summary>The job's newest steps, at most 50, oldest first; stepsHasMore says when older ones were left out.</summary>
    public IReadOnlyList<ExplainJobStep> Steps { get; init; }

    /// <summary>Whether the job has older steps than the ones listed.</summary>
    public bool StepsHasMore { get; init; }

    /// <summary>Why the job is in its state: for a Failed job, and a Ready or Idle job that still counts it, its newest failure; for a Cancelled job, its cancel's message followed by the operator who cancelled it, such as duplicate order (by alice), and null where the job's recording level writes no cancel event; null otherwise.</summary>
    public string? Reason { get; init; }

    /// <summary>The moves an operator can make from here.</summary>
    public IReadOnlyList<ExplainJobAction> NextActions { get; init; }

    public ExplainJobResponse(
        long JobId,
        JobRef JobRef,
        string JobNamespace,
        string JobName,
        JobStatusCode Status,
        string StatusMeaning,
        string Headline,
        ExplainJobWait? ActiveWait,
        ExplainJobLease? Lease,
        string? LastExecutedBy,
        IReadOnlyList<ExplainJobStep> Steps,
        bool StepsHasMore,
        string? Reason,
        IReadOnlyList<ExplainJobAction> NextActions
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Status = Status;
        this.StatusMeaning = StatusMeaning;
        this.Headline = Headline;
        this.ActiveWait = ActiveWait;
        this.Lease = Lease;
        this.LastExecutedBy = LastExecutedBy;
        this.Steps = Steps;
        this.StepsHasMore = StepsHasMore;
        this.Reason = Reason;
        this.NextActions = NextActions;
    }
}

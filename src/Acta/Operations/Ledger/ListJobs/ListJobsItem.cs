using System.Text.Json.Serialization;

namespace Acta;

/// <summary>One job in a page: its identity, lineage, status, and timing. The input is not included.</summary>
public sealed class ListJobsItem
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

    /// <summary>The internal id of the job's tenant; the JSON omits it and carries tenantName.</summary>
    [JsonIgnore]
    public int? TenantId { get; init; }

    /// <summary>The tenant the job is about, when it names one.</summary>
    public string? TenantName { get; init; }

    /// <summary>The parent job's internal id; the JSON omits it and carries parentJobRef.</summary>
    [JsonIgnore]
    public long? ParentJobId { get; init; }

    /// <summary>The ref of the job that started this one as a child; null for a job without a parent.</summary>
    public JobRef? ParentJobRef { get; init; }

    /// <summary>The lineage root job's internal id; the JSON omits it and carries lineageRootJobRef.</summary>
    [JsonIgnore]
    public long? LineageRootJobId { get; init; }

    /// <summary>The ref of the job at the root of the lineage this job belongs to; null for a root job.</summary>
    public JobRef? LineageRootJobRef { get; init; }

    /// <summary>The job's idempotency key, when it was enqueued with one.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The caller's correlation key, when the job was enqueued with one.</summary>
    public string? CorrelationKey { get; init; }

    /// <summary>The job's status.</summary>
    public JobStatusCode Status { get; init; }

    /// <summary>The job's priority.</summary>
    public JobPriorityCode Priority { get; init; }

    /// <summary>The lane the job runs in, or null; a lane runs one job at a time, in enqueue order.</summary>
    public string? Lane { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>When the job next becomes claimable, in UTC; null when it is not waiting on a time.</summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>How many times the job has been claimed; retries and reclaims count.</summary>
    public long ExecutionNumber { get; init; }

    /// <summary>How many attempts in a row have failed; a success resets it.</summary>
    public int FailureCount { get; init; }

    public ListJobsItem(
        long JobId,
        JobRef JobRef,
        string JobNamespace,
        string JobName,
        int? TenantId,
        string? TenantName,
        long? ParentJobId,
        JobRef? ParentJobRef,
        long? LineageRootJobId,
        JobRef? LineageRootJobRef,
        string? IdempotencyKey,
        string? CorrelationKey,
        JobStatusCode Status,
        JobPriorityCode Priority,
        string? Lane,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        DateTime? NextRunAtUtc,
        long ExecutionNumber,
        int FailureCount
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.TenantId = TenantId;
        this.TenantName = TenantName;
        this.ParentJobId = ParentJobId;
        this.ParentJobRef = ParentJobRef;
        this.LineageRootJobId = LineageRootJobId;
        this.LineageRootJobRef = LineageRootJobRef;
        this.IdempotencyKey = IdempotencyKey;
        this.CorrelationKey = CorrelationKey;
        this.Status = Status;
        this.Priority = Priority;
        this.Lane = Lane;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.NextRunAtUtc = NextRunAtUtc;
        this.ExecutionNumber = ExecutionNumber;
        this.FailureCount = FailureCount;
    }
}

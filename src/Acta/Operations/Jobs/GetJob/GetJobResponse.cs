using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One job: its identity, its place in its lineage, its status, when it runs next, who holds it, and when retention may delete it. The
/// input and the result are stated by format and size, not included; read each from its own route.
/// </summary>
public sealed class GetJobResponse
{
    /// <summary>The job's internal id; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>The job's ref; on a named ledger, its address.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>Whether the job is an ordinary job, a scheduled occurrence root, or a permanent job.</summary>
    public JobKind Kind { get; init; }

    /// <summary>The namespace of the job's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The internal id of the job's definition; the JSON omits it.</summary>
    [JsonIgnore]
    public int DefinitionId { get; init; }

    /// <summary>The name of the job's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The lineage root job's internal id; the JSON omits it and carries lineageRootJobRef.</summary>
    [JsonIgnore]
    public long? LineageRootJobId { get; init; }

    /// <summary>The ref of the job at the root of the lineage this job belongs to; null for a root job.</summary>
    public JobRef? LineageRootJobRef { get; init; }

    /// <summary>The parent job's internal id; the JSON omits it and carries parentJobRef.</summary>
    [JsonIgnore]
    public long? ParentJobId { get; init; }

    /// <summary>The ref of the job that started this one as a child; null for a job without a parent.</summary>
    public JobRef? ParentJobRef { get; init; }

    /// <summary>The internal id of the job's tenant; the JSON omits it and carries tenantName.</summary>
    [JsonIgnore]
    public int? TenantId { get; init; }

    /// <summary>The tenant the job is about, when it names one.</summary>
    public string? TenantName { get; init; }

    /// <summary>The job's idempotency key, when it was enqueued with one.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The caller's correlation key, when the job was enqueued with one.</summary>
    public string? CorrelationKey { get; init; }

    /// <summary>The job's concurrency key, when it was enqueued with one; jobs that share a key run at most as many at once as the definition's concurrency limit allows.</summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>The id of the format the job's input is stored in; 0 when the job has no input.</summary>
    public byte InputFormatId { get; init; }

    /// <summary>The stored input's size in bytes; null when the job has no input.</summary>
    public long? InputByteLength { get; init; }

    /// <summary>The id of the format the job's result is stored in; 0 while the job holds no result.</summary>
    public byte ResultFormatId { get; init; }

    /// <summary>The stored result's size in bytes; null while the job holds no result.</summary>
    public long? ResultByteLength { get; init; }

    /// <summary>The job's status.</summary>
    public JobStatus Status { get; init; }

    /// <summary>The job's priority.</summary>
    public JobPriority Priority { get; init; }

    /// <summary>The lane the job runs in, or null; a lane runs one job at a time, in enqueue order.</summary>
    public string? Lane { get; init; }

    /// <summary>The internal id of the job this one is blocked behind; the JSON omits it and carries blockedBehindJobRef.</summary>
    [JsonIgnore]
    public long? BlockedBehindJobId { get; init; }

    /// <summary>While the job is blocked behind its lane, the ref of the job that moves the lane on: the lane's running job, or else its oldest unfinished one. Null otherwise.</summary>
    public JobRef? BlockedBehindJobRef { get; init; }

    /// <summary>When the job next becomes claimable, in UTC; null when it is not waiting on a time.</summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>How many times the job has been claimed; retries and reclaims count.</summary>
    public long ExecutionNumber { get; init; }

    /// <summary>
    /// The retry budget's count: the failures charged since the job last succeeded or was restarted. A wait, a sleep and a
    /// reschedule charge none.
    /// </summary>
    public int FailureCount { get; init; }

    /// <summary>The internal id of the worker holding the lease; the JSON omits it and carries leasedByWorkerRef.</summary>
    [JsonIgnore]
    public int? LeasedByWorkerId { get; init; }

    /// <summary>When the lease of the worker running the job expires, in UTC; null when no worker holds one.</summary>
    public DateTime? LeaseExpiresAtUtc { get; init; }

    /// <summary>When retention may delete the job, in UTC; null when no such time is set.</summary>
    public DateTime? RetentionUntilUtc { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The ref of the worker that holds the job's lease; null when none does.</summary>
    public WorkerRef? LeasedByWorkerRef { get; init; }

    /// <summary>The job's version, which every status change and every pause, resume, restart, cancel, reschedule, reprioritize, or input update increments, as does a deploy that changes a permanent job's input; heartbeats, progress, variables, and steps leave it as it is. Those seven controls take it as expectedVersion, which makes the call a compare-and-set.</summary>
    public long Version { get; init; }

    /// <summary>Whether the job is executing past its lease on the database clock: its worker stopped heartbeating, and crash recovery reclaims it on its next pass.</summary>
    public bool LeaseLapsed { get; init; }

    /// <summary>
    /// The message a failed job failed with, from its final failure event. Null for any other status, for a failure that recorded
    /// no message, and once retention has deleted the event.
    /// </summary>
    public string? FailureMessage { get; init; }

    public GetJobResponse(
        long JobId,
        JobRef JobRef,
        JobKind Kind,
        string JobNamespace,
        int DefinitionId,
        string JobName,
        long? LineageRootJobId,
        JobRef? LineageRootJobRef,
        long? ParentJobId,
        JobRef? ParentJobRef,
        int? TenantId,
        string? TenantName,
        string? IdempotencyKey,
        string? CorrelationKey,
        string? ConcurrencyKey,
        byte InputFormatId,
        long? InputByteLength,
        byte ResultFormatId,
        long? ResultByteLength,
        JobStatus Status,
        JobPriority Priority,
        string? Lane,
        long? BlockedBehindJobId,
        JobRef? BlockedBehindJobRef,
        DateTime? NextRunAtUtc,
        long ExecutionNumber,
        int FailureCount,
        int? LeasedByWorkerId,
        DateTime? LeaseExpiresAtUtc,
        DateTime? RetentionUntilUtc,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        WorkerRef? LeasedByWorkerRef,
        long Version,
        bool LeaseLapsed = false
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.Kind = Kind;
        this.JobNamespace = JobNamespace;
        this.DefinitionId = DefinitionId;
        this.JobName = JobName;
        this.LineageRootJobId = LineageRootJobId;
        this.LineageRootJobRef = LineageRootJobRef;
        this.ParentJobId = ParentJobId;
        this.ParentJobRef = ParentJobRef;
        this.TenantId = TenantId;
        this.TenantName = TenantName;
        this.IdempotencyKey = IdempotencyKey;
        this.CorrelationKey = CorrelationKey;
        this.ConcurrencyKey = ConcurrencyKey;
        this.InputFormatId = InputFormatId;
        this.InputByteLength = InputByteLength;
        this.ResultFormatId = ResultFormatId;
        this.ResultByteLength = ResultByteLength;
        this.Status = Status;
        this.Priority = Priority;
        this.Lane = Lane;
        this.BlockedBehindJobId = BlockedBehindJobId;
        this.BlockedBehindJobRef = BlockedBehindJobRef;
        this.NextRunAtUtc = NextRunAtUtc;
        this.ExecutionNumber = ExecutionNumber;
        this.FailureCount = FailureCount;
        this.LeasedByWorkerId = LeasedByWorkerId;
        this.LeaseExpiresAtUtc = LeaseExpiresAtUtc;
        this.RetentionUntilUtc = RetentionUntilUtc;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.LeasedByWorkerRef = LeasedByWorkerRef;
        this.Version = Version;
        this.LeaseLapsed = LeaseLapsed;
    }
}

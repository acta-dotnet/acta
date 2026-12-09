namespace Acta.AspNetCore;

/// <summary>
/// Body of the enqueue: which definition to run, its input, and the keys, priority, lane, timing, and tags the job takes.
/// </summary>
internal sealed class EnqueueJobRequest
{
    /// <summary>The namespace of the definition to enqueue.</summary>
    public string? JobNamespace { get; init; }

    /// <summary>The name of the definition to enqueue, within jobNamespace.</summary>
    public string? JobName { get; init; }

    /// <summary>The job's input as a payload envelope; omitted or null enqueues a job without input.</summary>
    public JobPayloadBody? Input { get; init; }

    /// <summary>
    /// A key that makes the enqueue repeat-safe within the namespace: a second enqueue with the same key
    /// matches the first job and enqueues nothing. A key is any text, stored trimmed and compared exactly, of at most
    /// 128 UTF-16 code units; an empty key, a control character, and half of a surrogate pair are refused.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// A key of the caller's that ties this job to related work, copied onto the job's events: any text as an
    /// idempotency key is, of at most 64 UTF-16 code units.
    /// </summary>
    public string? CorrelationKey { get; init; }

    /// <summary>The tenant the job is about; it must be registered and not suspended.</summary>
    public string? TenantName { get; init; }

    /// <summary>The job's priority; omitted, the job takes its definition's.</summary>
    public JobPriorityCode? Priority { get; init; }

    /// <summary>How many seconds to wait before the job first runs; send this or nextRunAtUtc, not both.</summary>
    public int? DelaySeconds { get; init; }

    /// <summary>When the job should first run, in UTC; omitted, it runs as soon as a worker claims it.</summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>The lane to run the job in; omitted, the job takes its definition's lane when it declares one.</summary>
    public string? Lane { get; init; }

    /// <summary>
    /// A key that limits how many jobs sharing it run at once, any text as an idempotency key is; omitted, the
    /// definition's name is the key.
    /// </summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>Tags to set on the job as it is enqueued.</summary>
    public IReadOnlyList<TagInput>? Tags { get; init; }

    public EnqueueJobRequest(
        string? JobNamespace = null,
        string? JobName = null,
        JobPayloadBody? Input = null,
        string? IdempotencyKey = null,
        string? CorrelationKey = null,
        string? TenantName = null,
        JobPriorityCode? Priority = null,
        int? DelaySeconds = null,
        DateTime? NextRunAtUtc = null,
        string? Lane = null,
        string? ConcurrencyKey = null,
        IReadOnlyList<TagInput>? Tags = null
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Input = Input;
        this.IdempotencyKey = IdempotencyKey;
        this.CorrelationKey = CorrelationKey;
        this.TenantName = TenantName;
        this.Priority = Priority;
        this.DelaySeconds = DelaySeconds;
        this.NextRunAtUtc = NextRunAtUtc;
        this.Lane = Lane;
        this.ConcurrencyKey = ConcurrencyKey;
        this.Tags = Tags;
    }
}

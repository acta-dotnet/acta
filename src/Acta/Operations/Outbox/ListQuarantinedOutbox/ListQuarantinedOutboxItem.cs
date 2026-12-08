namespace Acta;

/// <summary>
/// One quarantined outbox row: what it would enqueue, when it was staged, and why relaying it failed. Its payload stays in the producer's
/// database.
/// </summary>
public sealed class ListQuarantinedOutboxItem
{
    /// <summary>The bare ref of the job the row would enqueue: the row is in no ledger yet.</summary>
    public JobRef JobRef { get; init; }

    /// <summary>The namespace of the job the row would enqueue.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the definition the row would enqueue.</summary>
    public string JobName { get; init; }

    /// <summary>The idempotency key the row would enqueue with, when it has one.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The correlation key the row would enqueue with, when it has one.</summary>
    public string? CorrelationKey { get; init; }

    /// <summary>The tenant the job is about, when it names one.</summary>
    public string? TenantName { get; init; }

    /// <summary>How many times relaying the row failed.</summary>
    public int FailureCount { get; init; }

    /// <summary>The last relay error; null when none was recorded.</summary>
    public string? LastError { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    public ListQuarantinedOutboxItem(
        JobRef JobRef,
        string JobNamespace,
        string JobName,
        string? IdempotencyKey,
        string? CorrelationKey,
        string? TenantName,
        int FailureCount,
        string? LastError,
        DateTime CreatedAtUtc
    )
    {
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.IdempotencyKey = IdempotencyKey;
        this.CorrelationKey = CorrelationKey;
        this.TenantName = TenantName;
        this.FailureCount = FailureCount;
        this.LastError = LastError;
        this.CreatedAtUtc = CreatedAtUtc;
    }
}

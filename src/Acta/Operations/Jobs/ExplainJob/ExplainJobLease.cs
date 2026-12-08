using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// The lease on an executing job, and whether the worker that holds it is alive. Once the lease has expired, recovery reclaims the job on
/// its next pass. The worker's ref and deployment version are null once retention has removed the worker.
/// </summary>
public sealed class ExplainJobLease
{
    /// <summary>The internal id of the worker holding the lease; the JSON omits it and carries workerRef.</summary>
    [JsonIgnore]
    public int WorkerId { get; init; }

    /// <summary>The deployment version of the worker that holds the lease, when it is known; workerRef names the worker.</summary>
    public string? WorkerVersion { get; init; }

    /// <summary>When the lease expires, in UTC.</summary>
    public DateTime? ExpiresAtUtc { get; init; }

    /// <summary>Whether the lease has expired.</summary>
    public bool Expired { get; init; }

    /// <summary>When the worker last sent a heartbeat, in UTC.</summary>
    public DateTime? WorkerLastSeenAtUtc { get; init; }

    /// <summary>Whether recovery has marked the worker dead, a dead-worker window without a heartbeat; the worker list's stale flag judges the shorter lease window.</summary>
    public bool WorkerDead { get; init; }

    /// <summary>What recovery will do with the job, in a sentence.</summary>
    public string RecoveryExpectation { get; init; }

    /// <summary>The ref of the worker that holds the lease.</summary>
    public WorkerRef? WorkerRef { get; init; }

    public ExplainJobLease(
        int WorkerId,
        string? WorkerVersion,
        DateTime? ExpiresAtUtc,
        bool Expired,
        DateTime? WorkerLastSeenAtUtc,
        bool WorkerDead,
        string RecoveryExpectation,
        WorkerRef? WorkerRef
    )
    {
        this.WorkerId = WorkerId;
        this.WorkerVersion = WorkerVersion;
        this.ExpiresAtUtc = ExpiresAtUtc;
        this.Expired = Expired;
        this.WorkerLastSeenAtUtc = WorkerLastSeenAtUtc;
        this.WorkerDead = WorkerDead;
        this.RecoveryExpectation = RecoveryExpectation;
        this.WorkerRef = WorkerRef;
    }
}

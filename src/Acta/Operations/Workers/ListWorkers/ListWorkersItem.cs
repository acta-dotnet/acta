using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One worker in a page: its ref, namespace, and status, what it reported at start (host machine, deployment version, engine version,
/// runtime version, process id, executor capacity), and when it started, last sent a heartbeat, and last changed, with
/// whether that heartbeat is stale.
/// </summary>
public sealed class ListWorkersItem
{
    /// <summary>The worker's ref; on a named ledger, its address.</summary>
    public WorkerRef WorkerRef { get; init; }

    /// <summary>The worker's internal id; the JSON omits it and carries workerRef.</summary>
    [JsonIgnore]
    public int WorkerId { get; init; }

    /// <summary>The namespace the worker runs jobs for.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The worker's status.</summary>
    public WorkerStatusCode Status { get; init; }

    /// <summary>The name of the machine the worker runs on.</summary>
    public string HostName { get; init; }

    /// <summary>The version of the application the worker runs, as the host named it.</summary>
    public string DeploymentVersion { get; init; }

    /// <summary>The version of Acta the worker runs, when it reported one.</summary>
    public string? EngineVersion { get; init; }

    /// <summary>The .NET runtime version the worker runs on, when it reported one.</summary>
    public string? DotnetVersion { get; init; }

    /// <summary>The worker's operating-system process id, when it reported one.</summary>
    public int? ProcessId { get; init; }

    /// <summary>The most jobs the worker runs at once.</summary>
    public int MaxConcurrentExecutors { get; init; }

    /// <summary>When the worker last sent a heartbeat, in UTC.</summary>
    public DateTime LastSeenAtUtc { get; init; }

    /// <summary>Whether the worker is active or draining and past its own expiry, one lease window of its own after its last heartbeat, judged on the database clock: past it the worker's jobs are reclaimable, and the overview counts it among the stale workers.</summary>
    public bool Stale { get; init; }

    /// <summary>When the worker started, in UTC.</summary>
    public DateTime StartedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    public ListWorkersItem(
        WorkerRef WorkerRef,
        int WorkerId,
        string JobNamespace,
        WorkerStatusCode Status,
        string HostName,
        string DeploymentVersion,
        string? EngineVersion,
        string? DotnetVersion,
        int? ProcessId,
        int MaxConcurrentExecutors,
        DateTime LastSeenAtUtc,
        bool Stale,
        DateTime StartedAtUtc,
        DateTime ModifiedAtUtc
    )
    {
        this.WorkerRef = WorkerRef;
        this.WorkerId = WorkerId;
        this.JobNamespace = JobNamespace;
        this.Status = Status;
        this.HostName = HostName;
        this.DeploymentVersion = DeploymentVersion;
        this.EngineVersion = EngineVersion;
        this.DotnetVersion = DotnetVersion;
        this.ProcessId = ProcessId;
        this.MaxConcurrentExecutors = MaxConcurrentExecutors;
        this.LastSeenAtUtc = LastSeenAtUtc;
        this.Stale = Stale;
        this.StartedAtUtc = StartedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
    }
}

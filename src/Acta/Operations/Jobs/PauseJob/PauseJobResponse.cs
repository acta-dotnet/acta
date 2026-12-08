using System.Text.Json.Serialization;

namespace Acta;

/// <summary>What pausing a job did, and the job's status and version after the attempt.</summary>
public sealed class PauseJobResponse : IJobControlResponse
{
    /// <summary>The job's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>What the call did: applied; already-in-state, when the job is already paused and is left as it is; rejected, when the job's status refuses it; version-conflict, when expectedVersion is stale; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The job's status after the call; null when the job was not found.</summary>
    public JobStatusCode? Status { get; init; }

    /// <summary>The job's version after the call; on a version conflict, the version it has now; null when the job was not found.</summary>
    public long? Version { get; init; }

    public PauseJobResponse(long JobId, ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.JobId = JobId;
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}

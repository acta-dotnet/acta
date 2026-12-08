using System.Text.Json.Serialization;

namespace Acta;

/// <summary>What clearing a signal from a job did, and the job's status after the attempt; a clear carries no version.</summary>
public sealed class ClearJobSignalResponse : IJobControlResponse
{
    /// <summary>The job's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>What the call did: applied; already-in-state, when the job holds no such signal; rejected, when the job has not finished and is not a permanent job between firings, or is a system job; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The job's status after the call; null when the job was not found.</summary>
    public JobStatusCode? Status { get; init; }

    /// <summary>Why a rejected clear was rejected: job-not-finished or system-job; null otherwise.</summary>
    public string? Reason { get; init; }

    public ClearJobSignalResponse(long JobId, ControlAction Action, JobStatusCode? Status, string? Reason = null)
    {
        this.JobId = JobId;
        this.Action = Action;
        this.Status = Status;
        this.Reason = Reason;
    }

    long? IControlResponse.Version => null;
}

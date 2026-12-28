using System.Text.Json.Serialization;

namespace Acta;

/// <summary>What raising a signal on a job did, and the job's status after the attempt; a raise carries no version.</summary>
public sealed class RaiseJobSignalResponse : IJobControlResponse
{
    /// <summary>The job's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public long JobId { get; init; }

    /// <summary>What the call did: applied; already-in-state, when the signal was raised before with this value; rejected, when the job is finished, the signal holds another value, or its wait expired, since a signal keeps its first value; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The job's status after the call; null when the job was not found.</summary>
    public JobStatus? Status { get; init; }

    /// <summary>
    /// Why a rejected raise was rejected: <see cref="SignalRejectionReasons.JobFinished"/>,
    /// <see cref="SignalRejectionReasons.WaitExpired"/>, or <see cref="SignalRejectionReasons.ValueDiffers"/>; null otherwise,
    /// and where the signal was gone before the reason was read.
    /// </summary>
    public string? Reason { get; init; }

    public RaiseJobSignalResponse(long JobId, ControlAction Action, JobStatus? Status, string? Reason = null)
    {
        this.JobId = JobId;
        this.Action = Action;
        this.Status = Status;
        this.Reason = Reason;
    }

    long? IControlResponse.Version => null;
}

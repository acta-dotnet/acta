using System.Text.Json.Serialization;

namespace Acta.AspNetCore;

/// <summary>Body of the job's reprioritize: the new priority, and optionally a reason and an expected version.</summary>
internal sealed class ReprioritizeJobRequest : IControlRequest
{
    /// <summary>The priority to give the job.</summary>
    [JsonRequired]
    public JobPriorityCode Priority { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    /// <summary>
    /// The job's version as the caller last read it; when the job has another version the call answers
    /// version-conflict and changes nothing. Omit it to act on the job whatever its version.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    public ReprioritizeJobRequest(JobPriorityCode Priority, string? ReasonMessage = null, long? ExpectedVersion = null)
    {
        this.Priority = Priority;
        this.ReasonMessage = ReasonMessage;
        this.ExpectedVersion = ExpectedVersion;
    }
}

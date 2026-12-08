namespace Acta.AspNetCore;

/// <summary>Optional body of the job's restart: a reason, and the expected version that makes the call a compare-and-set.</summary>
internal sealed class RestartJobRequest : IControlRequest
{
    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    /// <summary>
    /// The job's version as the caller last read it; when the job has another version the call answers
    /// version-conflict and changes nothing. Omit it to act on the job whatever its version.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    public RestartJobRequest(string? ReasonMessage = null, long? ExpectedVersion = null)
    {
        this.ReasonMessage = ReasonMessage;
        this.ExpectedVersion = ExpectedVersion;
    }
}

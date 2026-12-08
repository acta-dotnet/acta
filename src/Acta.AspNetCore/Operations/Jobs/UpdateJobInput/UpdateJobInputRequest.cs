namespace Acta.AspNetCore;

/// <summary>
/// Body of <c>PUT /jobs/{jobRef}/input</c>: the payload envelope that replaces the job's input, required. A json input
/// replaces any stored format; base64 replaces only a binary-format input, and its <c>formatId</c> is the stored one.
/// </summary>
internal sealed class UpdateJobInputRequest : IControlRequest
{
    /// <summary>The input to give the job, as a payload envelope.</summary>
    public JobPayloadBody? Input { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    /// <summary>
    /// The job's version as the caller last read it; when the job has another version the call answers
    /// version-conflict and changes nothing. Omit it to act on the job whatever its version.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    public UpdateJobInputRequest(JobPayloadBody? Input = null, string? ReasonMessage = null, long? ExpectedVersion = null)
    {
        this.Input = Input;
        this.ReasonMessage = ReasonMessage;
        this.ExpectedVersion = ExpectedVersion;
    }
}

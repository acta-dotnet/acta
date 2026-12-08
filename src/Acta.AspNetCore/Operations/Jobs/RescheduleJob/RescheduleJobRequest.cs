namespace Acta.AspNetCore;

/// <summary>Optional body of the job's reschedule: when it should run, a reason, and an expected version.</summary>
internal sealed class RescheduleJobRequest : IControlRequest
{
    /// <summary>When the job should run, in UTC; omitted means now.</summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    /// <summary>
    /// The job's version as the caller last read it; when the job has another version the call answers
    /// version-conflict and changes nothing. Omit it to act on the job whatever its version.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    public RescheduleJobRequest(DateTime? NextRunAtUtc = null, string? ReasonMessage = null, long? ExpectedVersion = null)
    {
        this.NextRunAtUtc = NextRunAtUtc;
        this.ReasonMessage = ReasonMessage;
        this.ExpectedVersion = ExpectedVersion;
    }
}

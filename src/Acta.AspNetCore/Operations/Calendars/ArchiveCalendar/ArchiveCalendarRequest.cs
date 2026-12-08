namespace Acta.AspNetCore;

/// <summary>Body of the calendar archive: optionally the published version the operator last read, and an optional reason.</summary>
internal sealed class ArchiveCalendarRequest : IControlRequest
{
    /// <summary>
    /// The number of the published version as the caller last read it; when another is in force the call
    /// answers rejected and changes nothing. Leave it out to archive whatever is in force.
    /// </summary>
    public long? ExpectedCurrentVersion { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public ArchiveCalendarRequest(long? ExpectedCurrentVersion, string? ReasonMessage = null)
    {
        this.ExpectedCurrentVersion = ExpectedCurrentVersion;
        this.ReasonMessage = ReasonMessage;
    }
}

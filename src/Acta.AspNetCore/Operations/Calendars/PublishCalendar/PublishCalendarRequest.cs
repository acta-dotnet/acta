namespace Acta.AspNetCore;

/// <summary>
/// Body of the calendar publication: the draft to publish, optionally the published version the operator last read, what to do about
/// overdue occurrences, and an optional reason.
/// </summary>
internal sealed class PublishCalendarRequest : IControlRequest
{
    /// <summary>
    /// The number of the published version as the caller last read it; 0 when none is published.
    /// When another is in force, the call answers version-conflict and changes nothing; leave it out to publish whatever is in force.
    /// </summary>
    public long? ExpectedCurrentVersion { get; init; }

    /// <summary>
    /// The number of the draft version to publish; the version already in force answers already-in-state
    /// and retimes nothing.
    /// </summary>
    public long? CandidateVersion { get; init; }

    /// <summary>
    /// What to do when a schedule that names the family holds an overdue occurrence; refuse, the default,
    /// rejects the publication.
    /// </summary>
    public OverdueDecisionCode OverdueDecision { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public PublishCalendarRequest(
        long? ExpectedCurrentVersion,
        long? CandidateVersion,
        OverdueDecisionCode OverdueDecision = OverdueDecisionCode.Refuse,
        string? ReasonMessage = null
    )
    {
        this.ExpectedCurrentVersion = ExpectedCurrentVersion;
        this.CandidateVersion = CandidateVersion;
        this.OverdueDecision = OverdueDecision;
        this.ReasonMessage = ReasonMessage;
    }
}

using System.Text.Json;

namespace Acta.AspNetCore;

/// <summary>
/// Body of the calendar draft: the family's role, the definition, optionally the newest version the operator last read, and an
/// optional reason.
/// </summary>
internal sealed class SaveCalendarDraftRequest : IControlRequest
{
    /// <summary>The role of the family the draft belongs to.</summary>
    public CalendarRoleCode Role { get; init; }

    /// <summary>The calendar's definition, as a JSON object.</summary>
    public JsonElement Definition { get; init; }

    /// <summary>
    /// The number of the family's newest version as the caller last read it; 0 for a family that has no
    /// version. When another is newest, the call answers version-conflict and changes nothing; leave it out to save whatever is newest.
    /// A definition equal to the newest version's answers already-in-state either way.
    /// </summary>
    public long? ExpectedLatestVersion { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public SaveCalendarDraftRequest(
        CalendarRoleCode Role,
        JsonElement Definition,
        long? ExpectedLatestVersion,
        string? ReasonMessage = null
    )
    {
        this.Role = Role;
        this.Definition = Definition;
        this.ExpectedLatestVersion = ExpectedLatestVersion;
        this.ReasonMessage = ReasonMessage;
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta.AspNetCore;

/// <summary>
/// One calendar family: its role, its published and newest version numbers, and the version this answer shows, with its status and
/// definition.
/// </summary>
internal sealed class GetCalendarResponse
{
    /// <summary>The namespace that holds the calendar family.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The calendar family's name within its namespace.</summary>
    public string CalendarName { get; init; }

    /// <summary>The calendar family's role, which says how schedules use it.</summary>
    public CalendarRoleCode Role { get; init; }

    /// <summary>
    /// The number of the published version in force; null when none is published. The publish and the
    /// archive take it as expectedCurrentVersion, and a publish sends 0 when none is published.
    /// </summary>
    public long? CurrentVersion { get; init; }

    /// <summary>The number of the family's newest version; the draft save takes it as expectedLatestVersion.</summary>
    public long LatestVersion { get; init; }

    /// <summary>The number of the version this answer shows.</summary>
    public long ShownVersion { get; init; }

    /// <summary>The status of the version this answer shows.</summary>
    public CalendarStatusCode ShownStatus { get; init; }

    /// <summary>The shown version's definition: a JSON object whose kind names its shape, as the draft save takes it.</summary>
    [JsonConverter(typeof(EmbeddedJsonConverter))]
    public JsonElement? Definition { get; init; }

    public GetCalendarResponse(
        string JobNamespace,
        string CalendarName,
        CalendarRoleCode Role,
        long? CurrentVersion,
        long LatestVersion,
        long ShownVersion,
        CalendarStatusCode ShownStatus,
        JsonElement? Definition
    )
    {
        this.JobNamespace = JobNamespace;
        this.CalendarName = CalendarName;
        this.Role = Role;
        this.CurrentVersion = CurrentVersion;
        this.LatestVersion = LatestVersion;
        this.ShownVersion = ShownVersion;
        this.ShownStatus = ShownStatus;
        this.Definition = Definition;
    }

    public static GetCalendarResponse From(Acta.GetCalendarResponse calendar) =>
        new(
            calendar.JobNamespace,
            calendar.CalendarName,
            calendar.Role,
            calendar.CurrentVersion,
            calendar.LatestVersion,
            calendar.ShownVersion,
            calendar.ShownStatus,
            JsonElement.Parse(calendar.Definition)
        );
}

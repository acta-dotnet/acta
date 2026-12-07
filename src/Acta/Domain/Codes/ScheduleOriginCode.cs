using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// Who owns a recurring schedule's declaration: application code via <c>[Schedule]</c> or <c>AddSchedule</c>,
/// or runtime callers via <see cref="ISchedules.UpsertAsync(ScheduleLookup, UpsertScheduleRequest, CancellationToken)"/>.
/// </summary>
[JsonConverter(typeof(ScheduleOriginCodeJsonConverter))]
[CodeKind("schedule-origin")]
public enum ScheduleOriginCode : byte
{
    [Code("unspecified", "Schedule origin not recognized by this build; the row was written by a newer Acta.")]
    Unspecified = 0,

    /// <summary>Declared in code and reconciled on deploy.</summary>
    [Code("declared", "Declared in application code and reconciled on deploy.")]
    Declared = 10,

    /// <summary>Created and managed at runtime through ISchedules.</summary>
    [Code("dynamic", "Created and managed at runtime; never modified or orphaned by deploy.")]
    Dynamic = 20,
}

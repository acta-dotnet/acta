using System.Text;

namespace Acta;

/// <summary>
/// One event list row. Details bytes are decoded after binding: only json details surface as text, using
/// the same UTF-8 convention operators use in raw SQL; opaque formats
/// surface as absent text instead of mojibake because only the producing worker knows their schema.
/// </summary>
[DbProjection(ByName = true)]
internal sealed record ListEventsRow(
    long EventId,
    EventCode EventCode,
    DateTime CreatedAtUtc,
    string JobNamespace,
    EntityCode EntityCode,
    long EntityId,
    string? JobName,
    JobRef? JobRef,
    long? LineageRootJobId,
    JobRef? LineageRootJobRef,
    int? DefinitionId,
    int? TenantId,
    string? TenantName,
    int WorkerId,
    WorkerRef? WorkerRef,
    long? ExecutionNumber,
    int? DurationMs,
    int? WaitMs,
    string? EventMessage,
    string? Actor,
    byte DetailsFormatId,
    byte[]? Details
)
{
    public ListEventsItem ToItem() =>
        new(
            EventId,
            EventCode,
            CreatedAtUtc,
            JobNamespace,
            EntityCode,
            EntityId,
            JobName,
            JobRef,
            LineageRootJobId,
            LineageRootJobRef,
            DefinitionId,
            TenantId,
            TenantName,
            WorkerId == 0 ? null : WorkerId,
            WorkerRef,
            ExecutionNumber,
            DurationMs,
            WaitMs,
            EventMessage,
            Actor,
            Details is not null && DetailsFormatId == JobPayloadFormat.Json.Id ? Encoding.UTF8.GetString(Details) : null
        );
}

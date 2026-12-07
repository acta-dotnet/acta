using System.Data.Common;

namespace Acta;

/// <summary>Query parameters for locking and reading the definition, schedule, and tenant before upserting a dynamic schedule.</summary>
internal sealed record GetScheduleUpsertTargetQuery(
    string JobNamespace,
    string JobName,
    string ScheduleName,
    string? TenantName,
    DbTransaction? Transaction = null
);

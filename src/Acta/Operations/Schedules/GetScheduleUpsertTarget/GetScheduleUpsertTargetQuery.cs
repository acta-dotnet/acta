using System.Data.Common;

namespace Acta;

/// <summary>Query parameters for locking and reading the definition, schedule, and tenant before upserting a dynamic schedule.</summary>
internal sealed class GetScheduleUpsertTargetQuery
{
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly string ScheduleName;
    public readonly string? TenantName;
    public readonly DbTransaction Transaction;

    public GetScheduleUpsertTargetQuery(
        string JobNamespace,
        string JobName,
        string ScheduleName,
        string? TenantName,
        DbTransaction Transaction
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ScheduleName = ScheduleName;
        this.TenantName = TenantName;
        this.Transaction = Transaction;
    }
}

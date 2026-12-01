using System.Globalization;
using System.Text;

namespace Acta;

/// <summary><see cref="ILedger.ListEventsAsync"/>: resolves the job and worker filters, then one keyset page, newest first.</summary>
internal sealed class ListEventsHandler(GetJobIdHandler getJobId, GetWorkerHandler getWorker, IDbSession session)
{
    public async Task<ListEventsResponse> HandleAsync(ListEventsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var jobNamespace = QueryValidation.ValidateNamespace(query.JobNamespace, nameof(query.JobNamespace));
        QueryValidation.ValidateEnum(query.EventCode, nameof(query.EventCode));
        QueryValidation.ValidateEnum(query.Entity, nameof(query.Entity));
        QueryValidation.ValidatePositiveId(query.EntityId, nameof(query.EntityId));
        if (query.EntityId is not null && query.Entity is null)
        {
            throw new InvalidQueryException("EntityId on ListEvents requires Entity; an id names a row only within its kind.");
        }
        if (query.IncludeTotal && query.Job is null && query.LineageRoot is null && query.EntityId is null)
        {
            throw new InvalidQueryException(
                "IncludeTotal on ListEvents requires Job, LineageRoot or EntityId; a global event count is unbounded work."
            );
        }

        QueryValidation.ValidatePositiveId((long?)query.TenantId, nameof(query.TenantId));
        var tenantName = QueryValidation.ValidateExtendedName(query.TenantName, nameof(query.TenantName));

        // A job or worker that is not there has no events: answered before the cursor is read. Every filter is resolved,
        // not only the first that finds nothing, so a ref addressed to another ledger is refused wherever it sits.
        long? jobId = null;
        long? lineageRootJobId = null;
        int? workerId = null;
        if (
            (query.Job is { } job && (jobId = (await getJobId.HandleAsync(new GetJobIdQuery(job), ct))?.JobId) is null)
            | (
                query.LineageRoot is { } root
                && (lineageRootJobId = (await getJobId.HandleAsync(new GetJobIdQuery(root), ct))?.JobId) is null
            )
            | (query.Worker is { } worker && (workerId = (await getWorker.HandleAsync(new GetWorkerQuery(worker), ct))?.WorkerId) is null)
        )
        {
            return new ListEventsResponse(
                [],
                null,
                false,
                JobsQueryLimits.NormalizePageSize(query.PageSize),
                query.IncludeTotal ? 0 : null
            );
        }

        var paging = Paging.Start(
            "ListEvents",
            "created_at_utc desc, event_id desc",
            [CursorKeyKind.Utc, CursorKeyKind.Long],
            query.Cursor,
            query.PageSize,
            [
                ("job", jobId?.ToString(CultureInfo.InvariantCulture)),
                ("root", lineageRootJobId?.ToString(CultureInfo.InvariantCulture)),
                ("ns", jobNamespace),
                ("event", ((byte?)query.EventCode)?.ToString(CultureInfo.InvariantCulture)),
                ("kind", ((byte?)query.Entity)?.ToString(CultureInfo.InvariantCulture)),
                ("entity", query.EntityId?.ToString(CultureInfo.InvariantCulture)),
                ("def", query.DefinitionId?.ToString(CultureInfo.InvariantCulture)),
                ("tenant", query.TenantId?.ToString(CultureInfo.InvariantCulture)),
                ("tenantName", tenantName),
                ("worker", workerId?.ToString(CultureInfo.InvariantCulture)),
                ("from", query.CreatedFromUtc?.ToString("O", CultureInfo.InvariantCulture)),
                ("to", query.CreatedToUtc?.ToString("O", CultureInfo.InvariantCulture)),
            ]
        );

        var read = DbProjectionResolver.Resolve<ListEventsRow>(session.LedgerName);
        var (rows, total) = await session.QueryPageAsync(
            "ListEvents",
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.JobIdFilter, jobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.LineageRootJobId, lineageRootJobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NamespaceFilter, jobNamespace));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.EventCode, query.EventCode));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.EntityCode, query.Entity));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.EntityId, query.EntityId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.DefinitionId, query.DefinitionId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.TenantId, query.TenantId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.TenantNameFilter, tenantName));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.WorkerId, workerId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.EventCreatedFromUtc, query.CreatedFromUtc));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.EventCreatedToUtc, query.CreatedToUtc));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorCreatedAtUtc, (DateTime?)paging.After?[0]));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorId, (long?)paging.After?[1]));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.PageTake, paging.Fetch));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null)
                );
            },
            reader => read(reader).ToItem(),
            ct
        );
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static item => [item.CreatedAtUtc, item.EventId]);
        return new ListEventsResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}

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
    AlertRef? AlertRef,
    string? CalendarName,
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
            Subject(),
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

    /// <summary>
    /// A namespace, definition or worker event stores its subject in namespace_id, definition_id or worker_id too, and a
    /// calendar event stores its calendar's namespace, so the joins those columns drive read the subject's row.
    /// </summary>
    private string? Subject() =>
        EntityCode switch
        {
            EntityCode.Job => JobRef?.ToString(),
            EntityCode.Worker => WorkerRef?.ToString(),
            EntityCode.Alert => AlertRef?.ToString(),
            EntityCode.Namespace => JobNamespace,
            EntityCode.Tenant => TenantName,
            EntityCode.Definition => JobName is null ? null : $"{JobNamespace}/{JobName}",
            EntityCode.Calendar => CalendarName is null ? null : $"{JobNamespace}/{CalendarName}",
            _ => null,
        };
}

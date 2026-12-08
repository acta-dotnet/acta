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
        GetWorkerResponse? resolvedWorker = null;
        if (
            (query.Job is { } job && (jobId = (await getJobId.HandleAsync(new GetJobIdQuery(job), ct))?.JobId) is null)
            | (
                query.LineageRoot is { } root
                && (lineageRootJobId = (await getJobId.HandleAsync(new GetJobIdQuery(root), ct))?.JobId) is null
            )
            | (query.Worker is { } worker && (resolvedWorker = await getWorker.HandleAsync(new GetWorkerQuery(worker), ct)) is null)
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
        int? workerId = resolvedWorker?.WorkerId;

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

        // Every non-zero worker_id event belongs to that worker's immutable namespace, and every worker lifecycle
        // event (WorkerStarted, WorkerStopped, WorkerDied) carries subject (EntityCode.Worker, worker_id). Binding
        // those implied predicates lets PostgreSQL, SQL Server, and SQLite seek ix_events_entity_timeline,
        // pk_events, or ix_events_namespace_created directly instead of scanning events across all namespaces.
        var sqlNamespace = jobNamespace ?? resolvedWorker?.JobNamespace;
        var sqlEntity = query.Entity;
        var sqlEntityId = query.EntityId;
        if (
            workerId is { } wid
            && (
                (
                    query.Entity is null
                    && query.EntityId is null
                    && query.EventCode is EventCode.WorkerStarted or EventCode.WorkerStopped or EventCode.WorkerDied
                ) || (query.Entity == EntityCode.Worker && query.EntityId is null)
            )
        )
        {
            sqlEntity = EntityCode.Worker;
            sqlEntityId = wid;
        }

        var read = DbProjectionResolver.Resolve<ListEventsRow>(session.LedgerName);
        var (rows, total) = await session.QueryPageAsync(
            "ListEvents",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.Event.LineageRootJobId, lineageRootJobId);
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, sqlNamespace);
                cmd.Add(session.Dialect, ActaSchema.Event.EventCode, query.EventCode);
                cmd.Add(session.Dialect, ActaSchema.Event.EntityCode, sqlEntity);
                cmd.Add(session.Dialect, ActaSchema.Event.EntityId, sqlEntityId);
                cmd.Add(session.Dialect, ActaSchema.Event.DefinitionId, query.DefinitionId);
                cmd.Add(session.Dialect, ActaSchema.Event.TenantId, query.TenantId);
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, tenantName);
                cmd.Add(session.Dialect, ActaSchema.Event.WorkerId, workerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.EventCreatedFromUtc, query.CreatedFromUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.EventCreatedToUtc, query.CreatedToUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorCreatedAtUtc, (DateTime?)paging.After?[0]);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorId, (long?)paging.After?[1]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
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
internal sealed class ListEventsRow
{
    public readonly long EventId;
    public readonly EventCode EventCode;
    public readonly DateTime CreatedAtUtc;
    public readonly string JobNamespace;
    public readonly EntityCode EntityCode;
    public readonly long EntityId;
    public readonly string? JobName;
    public readonly JobRef? JobRef;
    public readonly long? LineageRootJobId;
    public readonly JobRef? LineageRootJobRef;
    public readonly int? DefinitionId;
    public readonly int? TenantId;
    public readonly string? TenantName;
    public readonly int WorkerId;
    public readonly WorkerRef? WorkerRef;
    public readonly AlertRef? AlertRef;
    public readonly string? CalendarName;
    public readonly long? ExecutionNumber;
    public readonly int? DurationMs;
    public readonly int? WaitMs;
    public readonly string? EventMessage;
    public readonly string? Actor;
    public readonly byte DetailsFormatId;
    public readonly byte[]? Details;

    public ListEventsRow(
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
        this.EventId = EventId;
        this.EventCode = EventCode;
        this.CreatedAtUtc = CreatedAtUtc;
        this.JobNamespace = JobNamespace;
        this.EntityCode = EntityCode;
        this.EntityId = EntityId;
        this.JobName = JobName;
        this.JobRef = JobRef;
        this.LineageRootJobId = LineageRootJobId;
        this.LineageRootJobRef = LineageRootJobRef;
        this.DefinitionId = DefinitionId;
        this.TenantId = TenantId;
        this.TenantName = TenantName;
        this.WorkerId = WorkerId;
        this.WorkerRef = WorkerRef;
        this.AlertRef = AlertRef;
        this.CalendarName = CalendarName;
        this.ExecutionNumber = ExecutionNumber;
        this.DurationMs = DurationMs;
        this.WaitMs = WaitMs;
        this.EventMessage = EventMessage;
        this.Actor = Actor;
        this.DetailsFormatId = DetailsFormatId;
        this.Details = Details;
    }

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

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// The Ledger routes: the job list, the event list, one job's and one definition's event history, and the overview.
/// Every ref filter is checked here: a malformed ref is the 400, and a ref that names no row is the 404. A job filter goes
/// on by its internal id, so the ledger does not look it up again.
/// </summary>
internal static class LedgerEndpoints
{
    public static void Map(RouteGroupBuilder reads)
    {
        MapJobs(reads);
        MapEvents(reads);
        MapHistories(reads);
        GetOverviewEndpoint.Map(reads);
    }

    private static void MapJobs(RouteGroupBuilder reads) =>
        reads
            .MapList(
                "/jobs",
                new("listJobs", ActaPermissions.Read),
                "List jobs, newest first",
                ActaApiJsonContext.Relaxed.ListJobsResponse,
                static query =>
                    (
                        Query: new ListJobsQuery(
                            JobNamespace: query.Text("jobNamespace"),
                            Status: query.Code("status", JobStatusCodeExtensions.FromCode),
                            JobName: query.Text("jobName"),
                            TenantName: query.Text("tenantName"),
                            CorrelationKey: query.Text("correlationKey"),
                            PageSize: query.Int("pageSize"),
                            Cursor: query.Text("cursor"),
                            IncludeTotal: query.Bool("includeTotal") ?? false,
                            Tags: query.Tags(),
                            Finished: query.Bool("finished"),
                            Kind: query.Code("kind", JobKindCodeExtensions.FromCode),
                            Lane: query.Text("lane")
                        ),
                        Parent: query.Job("parentJobRef")
                    ),
                static async (call, bound) =>
                    await call.Operations.Ledger.ListJobsAsync(bound.Query with { Parent = await call.JobIdAsync(bound.Parent) }, call.Ct),
                [
                    new QueryParameterDoc("jobNamespace", QueryParameterKind.String, "Only jobs in this namespace."),
                    new QueryParameterDoc("jobName", QueryParameterKind.String, "Exact job name."),
                    new QueryParameterDoc("status", QueryParameterKind.String, "Exact job status as a kebab code.", CodeKind: "job-status"),
                    new QueryParameterDoc(
                        "finished",
                        QueryParameterKind.Bool,
                        "True restricts to finished jobs (succeeded, failed, cancelled), false to unfinished ones."
                    ),
                    new QueryParameterDoc("kind", QueryParameterKind.String, "Exact job kind as a kebab code.", CodeKind: "job-kind"),
                    new QueryParameterDoc(
                        "parentJobRef",
                        QueryParameterKind.String,
                        "Only direct children of this parent job ref." + RouteKeys.Addressed
                    ),
                    new QueryParameterDoc("correlationKey", QueryParameterKind.String, "Only jobs stamped with this correlation key."),
                    new QueryParameterDoc("tenantName", QueryParameterKind.String, "Only jobs admitted under this tenant name."),
                    new QueryParameterDoc("lane", QueryParameterKind.String, "Only jobs in this lane."),
                    .. QueryParameterDocExtensions.PagingCore,
                    .. QueryParameterDocExtensions.IncludeTotal,
                    .. QueryParameterDocExtensions.TagFilter,
                ]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);

    private static void MapEvents(RouteGroupBuilder reads) =>
        reads
            .MapList(
                "/events",
                new("listEvents", ActaPermissions.Read),
                "List events, newest first",
                ActaApiJsonContext.Relaxed.ListEventsResponse,
                static query =>
                    (
                        Query: new ListEventsQuery(
                            IncludeTotal: query.Bool("includeTotal") == true,
                            JobNamespace: query.Text("jobNamespace"),
                            EventCode: query.Code("eventCode", EventCodeExtensions.FromCode),
                            TenantName: query.Text("tenantName"),
                            Entity: query.Code("entity", EntityCodeExtensions.FromCode),
                            EntityId: query.Long("entityId"),
                            CreatedFromUtc: query.DateTime("createdFromUtc"),
                            CreatedToUtc: query.DateTime("createdToUtc"),
                            PageSize: query.Int("pageSize"),
                            Cursor: query.Text("cursor")
                        ),
                        Job: query.Job("jobRef"),
                        Lineage: query.Job("lineageRootJobRef"),
                        Worker: query.Worker("workerRef")
                    ),
                static async (call, bound) =>
                    await call.Operations.Ledger.ListEventsAsync(
                        bound.Query with
                        {
                            Job = await call.JobIdAsync(bound.Job),
                            LineageRoot = await call.JobIdAsync(bound.Lineage),
                            // A worker has no lookup by id, so the list reads the ref again after this read answers the 404.
                            Worker =
                                bound.Worker is { } worker && await call.Operations.Workers.GetAsync(worker, call.Ct) is null
                                    ? throw new TargetNotFoundException("Worker")
                                    : bound.Worker,
                        },
                        call.Ct
                    ),
                [
                    new QueryParameterDoc("jobNamespace", QueryParameterKind.String, "Only events recorded in this namespace."),
                    new QueryParameterDoc("jobRef", QueryParameterKind.String, "Only events for this job ref." + RouteKeys.Addressed),
                    new QueryParameterDoc(
                        "lineageRootJobRef",
                        QueryParameterKind.String,
                        "Only events in this lineage root's tree." + RouteKeys.Addressed
                    ),
                    new QueryParameterDoc(
                        "eventCode",
                        QueryParameterKind.String,
                        "Exact event code as its kebab string.",
                        CodeKind: "event"
                    ),
                    new QueryParameterDoc(
                        "entity",
                        QueryParameterKind.String,
                        "Only events about this kind of subject.",
                        CodeKind: "entity"
                    ),
                    new QueryParameterDoc(
                        "entityId",
                        QueryParameterKind.String,
                        "Only events about this subject id, the digits an event's entityId carries; requires entity."
                    ),
                    new QueryParameterDoc("tenantName", QueryParameterKind.String, "Only events stamped with this tenant name."),
                    new QueryParameterDoc(
                        "workerRef",
                        QueryParameterKind.String,
                        "Only events recorded by this worker ref." + RouteKeys.Addressed
                    ),
                    new QueryParameterDoc("createdFromUtc", QueryParameterKind.Instant, "Inclusive lower bound on the event instant."),
                    new QueryParameterDoc("createdToUtc", QueryParameterKind.Instant, "Exclusive upper bound on the event instant."),
                    .. QueryParameterDocExtensions.PagingCore,
                    new QueryParameterDoc(
                        "includeTotal",
                        QueryParameterKind.Bool,
                        "Also compute the row count; accepted only together with jobRef, with lineageRootJobRef, or with entity and entityId."
                    ),
                ]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);

    private static void MapHistories(RouteGroupBuilder reads)
    {
        reads
            .MapList(
                "/jobs/{jobRef}/events",
                new("listJobEvents", ActaPermissions.Read),
                "List one job's event timeline",
                ActaApiJsonContext.Relaxed.ListEventsResponse,
                static query =>
                    (
                        Job: RouteKeys.Job(query.Http),
                        Query: new ListEventsQuery(
                            EventCode: query.Code("eventCode", EventCodeExtensions.FromCode),
                            PageSize: query.Int("pageSize"),
                            Cursor: query.Text("cursor"),
                            IncludeTotal: query.Bool("includeTotal") ?? false
                        )
                    ),
                static async (call, bound) =>
                    await call.Operations.Ledger.ListEventsAsync(bound.Query with { Job = await call.JobIdAsync(bound.Job) }, call.Ct),
                [
                    new QueryParameterDoc(
                        "eventCode",
                        QueryParameterKind.String,
                        "Exact event code as its kebab string.",
                        CodeKind: "event"
                    ),
                    .. QueryParameterDocExtensions.PagingCore,
                    .. QueryParameterDocExtensions.IncludeTotal,
                ]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);

        // The audit trail keys on the catalog id, resolved from the natural key so the id stays off the wire; a key
        // that names no definition is the same 404 the definition read answers.
        reads
            .MapList(
                "/definitions/{jobNamespace}/{jobName}/events",
                new("listDefinitionEvents", ActaPermissions.Read),
                "List a definition's events (its jobs' lineage, not just changes)",
                ActaApiJsonContext.Relaxed.ListEventsResponse,
                static query =>
                    (
                        Namespace: query.Route("jobNamespace"),
                        Name: query.Route("jobName"),
                        Query: new ListEventsQuery(
                            EventCode: query.Code("eventCode", EventCodeExtensions.FromCode),
                            PageSize: query.Int("pageSize"),
                            Cursor: query.Text("cursor")
                        )
                    ),
                static async (call, bound) =>
                {
                    var definition = await call.Operations.Definitions.GetAsync(bound.Namespace, bound.Name, call.Ct)
                        ?? throw new TargetNotFoundException("Definition");
                    return await call.Operations.Ledger.ListEventsAsync(
                        // The namespace lets the read seek the namespace and event-code index; no index leads with the definition.
                        bound.Query with
                        {
                            JobNamespace = bound.Namespace,
                            DefinitionId = definition.DefinitionId,
                        },
                        call.Ct
                    );
                },
                [
                    new QueryParameterDoc(
                        "eventCode",
                        QueryParameterKind.String,
                        "Exact event code as its kebab string.",
                        CodeKind: "event"
                    ),
                    .. QueryParameterDocExtensions.PagingCore,
                ]
            )
            .WithDescription(
                "Takes no includeTotal: an event count is taken only for one job or one subject, since a wider count is unbounded work."
            )
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}

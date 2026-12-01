using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// The Outbox routes. Sources compose cross-peer from each namespace's <c>sys.outbox</c> slot result, so any host with
/// ledger access answers them; the quarantine listing opens the producer's source database and answers only where the
/// namespace's relay is registered. Requeue and discard park a command the next relay pass applies.
/// </summary>
internal static class OutboxEndpoints
{
    public static void Map(RouteGroupBuilder reads, RouteGroupBuilder controls, ActaEndpointOptions options)
    {
        reads.MapList(
            "/outbox/sources",
            new("listOutboxSources", ActaPermissions.Read),
            "List outbox relay sources with backlog and quarantine totals",
            ActaApiJsonContext.Relaxed.ListOutboxSourcesResponse,
            static query => new ListOutboxSourcesQuery(
                JobNamespace: query.Text("jobNamespace"),
                PageSize: query.Int("pageSize"),
                Cursor: query.Text("cursor")
            ),
            static (call, query) => call.Operations.Outbox.ListSourcesAsync(query, call.Ct),
            [
                new QueryParameterDoc("jobNamespace", QueryParameterKind.String, "Scope to one relay source's namespace; omit for all."),
                .. QueryParameterDocExtensions.PagingCore,
            ]
        );
        reads
            .MapList(
                "/outbox/{jobNamespace}/quarantined",
                new("listQuarantinedOutbox", ActaPermissions.Read),
                "List a relay source's quarantined staging rows",
                ActaApiJsonContext.Relaxed.ListQuarantinedOutboxResponse,
                static query => new ListQuarantinedOutboxQuery(
                    query.Route("jobNamespace"),
                    PageSize: query.Int("pageSize"),
                    Cursor: query.Text("cursor"),
                    IncludeTotal: query.Bool("includeTotal") ?? false
                ),
                static async (call, query) =>
                {
                    try
                    {
                        return await call.Operations.Outbox.ListQuarantinedAsync(query, call.Ct);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // The source is not registered on this host: a placement constraint, not a fault.
                        throw new RouteConflictException("Quarantine listing unavailable on this host.", ex.Message);
                    }
                },
                [.. QueryParameterDocExtensions.PagingCore, .. QueryParameterDocExtensions.IncludeTotal]
            )
            .ProducesProblem(StatusCodes.Status409Conflict);

        controls.MapCommand(
            "/outbox/{jobNamespace}/requeue",
            new("requeueOutbox", ActaPermissions.Control),
            "Return quarantined outbox rows to pending; the next relay pass applies it",
            options,
            ActaApiJsonContext.Relaxed.RequeueOutboxRequest,
            "Invalid outbox command.",
            [StatusCodes.Status202Accepted, StatusCodes.Status409Conflict, StatusCodes.Status404NotFound],
            Namespace,
            static (call, jobNamespace) =>
                call.Operations.Outbox.RequeueAsync(jobNamespace, call.Body?.JobRefs, call.ReasonMessage, call.Actor, call.Ct)
        );
        controls.MapCommand(
            "/outbox/{jobNamespace}/discard",
            new("discardOutbox", ActaPermissions.Admin),
            "Delete quarantined outbox rows, keeping the ids as audit evidence",
            options,
            ActaApiJsonContext.Relaxed.DiscardOutboxRequest,
            "Invalid outbox command.",
            [StatusCodes.Status202Accepted, StatusCodes.Status409Conflict, StatusCodes.Status404NotFound],
            Namespace,
            static (call, jobNamespace) =>
                call.Body!.JobRefs is null == call.Body.All
                    ? call.Operations.Outbox.DiscardAsync(
                        jobNamespace,
                        call.Body.JobRefs,
                        call.Body.All,
                        call.ReasonMessage,
                        call.Actor,
                        call.Ct
                    )
                    : throw new InvalidControlException("Invalid outbox command.", "Send jobRefs or all: true, exactly one."),
            bodyRequired: true
        );
    }

    private static string Namespace(HttpContext http) => RouteKeys.Value(http, "jobNamespace");
}

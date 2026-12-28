using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// The Alerts routes: the list, one alert, and the acknowledge and resolve verbs. An alert is addressed by
/// its public ref; the verbs are idempotent, so they answer 200 or 404 and never 409.
/// </summary>
internal static class AlertsEndpoints
{
    public static void Map(RouteGroupBuilder reads, RouteGroupBuilder controls, ActaEndpointOptions options)
    {
        reads
            .MapList(
                "/alerts",
                new("listAlerts", ActaPermissions.Read),
                "List alerts",
                ActaApiResponseJsonContext.Relaxed.ListAlertsResponse,
                static query =>
                    (
                        Query: new ListAlertsQuery(
                            JobNamespace: query.Text("jobNamespace"),
                            UnresolvedOnly: query.Bool("unresolvedOnly"),
                            SeverityAtLeast: query.Code("severityAtLeast", AlertSeverityExtensions.FromCode),
                            DeliveryStatus: query.Code("deliveryStatus", AlertDeliveryStatusExtensions.FromCode),
                            AcknowledgedOnly: query.Bool("acknowledgedOnly"),
                            PageSize: query.Int("pageSize"),
                            Cursor: query.Text("cursor"),
                            IncludeTotal: query.Bool("includeTotal") ?? false
                        )
                        {
                            DeduplicationKey = query.Text("deduplicationKey"),
                        },
                        Job: query.Job("jobRef")
                    ),
                static async (call, bound) =>
                    await call.Jobs.Alerts.ListAsync(bound.Query with { Job = await call.JobIdAsync(bound.Job) }, call.Ct),
                [
                    new QueryParameterDoc("jobNamespace", QueryParameterKind.String, "Only alerts raised in this namespace."),
                    new QueryParameterDoc(
                        "jobRef",
                        QueryParameterKind.String,
                        "Only alerts attached to this job ref." + RouteKeys.Addressed
                    ),
                    new QueryParameterDoc(
                        "deduplicationKey",
                        QueryParameterKind.String,
                        "Only alerts raised with exactly this deduplication key; jobNamespace is required with it."
                    ),
                    new QueryParameterDoc(
                        "severityAtLeast",
                        QueryParameterKind.String,
                        "Severity floor as a kebab code; lower severities are excluded.",
                        CodeKind: "alert-severity"
                    ),
                    new QueryParameterDoc("unresolvedOnly", QueryParameterKind.Bool, "True restricts to alerts with no resolved instant."),
                    new QueryParameterDoc(
                        "acknowledgedOnly",
                        QueryParameterKind.Bool,
                        "True restricts to acknowledged alerts, false to unacknowledged; omit for both."
                    ),
                    new QueryParameterDoc(
                        "deliveryStatus",
                        QueryParameterKind.String,
                        "Exact delivery status as a kebab code.",
                        CodeKind: "alert-delivery-status"
                    ),
                    .. QueryParameterDocExtensions.PagingCore,
                    .. QueryParameterDocExtensions.IncludeTotal,
                ]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);
        reads.MapDetail(
            "/alerts/{alertRef}",
            new("getAlert", ActaPermissions.Read),
            "Read one alert",
            "Alert",
            ActaApiResponseJsonContext.Relaxed.GetAlertResponse,
            static (http, call) => call.Jobs.Alerts.GetAsync(RouteKeys.Alert(http), call.Ct)
        );

        controls.MapCommand(
            "/alerts/{alertRef}/acknowledge",
            new("acknowledgeAlert", ActaPermissions.Control),
            "Acknowledge the alert: an operator has seen it",
            options,
            ActaApiJsonContext.Relaxed.AcknowledgeAlertRequest,
            ActaApiResponseJsonContext.Relaxed.AcknowledgeAlertResponse,
            "Invalid alert command.",
            [StatusCodes.Status200OK, StatusCodes.Status404NotFound],
            RouteKeys.Alert,
            static (call, alertRef) => call.Jobs.Alerts.AcknowledgeAsync(alertRef, call.ReasonMessage, call.Ct)
        );
        controls.MapCommand(
            "/alerts/{alertRef}/resolve",
            new("resolveAlert", ActaPermissions.Control),
            "Resolve the alert: its cause is handled",
            options,
            ActaApiJsonContext.Relaxed.ResolveAlertRequest,
            ActaApiResponseJsonContext.Relaxed.ResolveAlertResponse,
            "Invalid alert command.",
            [StatusCodes.Status200OK, StatusCodes.Status404NotFound],
            RouteKeys.Alert,
            static (call, alertRef) => call.Jobs.Alerts.ResolveAsync(alertRef, call.ReasonMessage, call.Ct)
        );
    }
}

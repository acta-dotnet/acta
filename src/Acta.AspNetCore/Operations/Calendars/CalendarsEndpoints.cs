using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// The Calendars routes: the catalog list, one family, its versions and the schedules naming it, the calendar screen, a
/// version's preview, and save draft, publish, and archive. A family is addressed by its namespace and calendar name; the namespace <c>sys</c> holds
/// the shared families.
/// </summary>
internal static class CalendarsEndpoints
{
    public static void Map(RouteGroupBuilder reads, RouteGroupBuilder controls, ActaEndpointOptions options)
    {
        reads.MapList(
            "/calendars",
            new("listCalendars", ActaPermissions.Read),
            "List calendar families, the shared ones in sys included",
            ActaApiResponseJsonContext.Relaxed.ListCalendarsResponse,
            static query => new ListCalendarsQuery(
                JobNamespace: query.Text("jobNamespace"),
                Role: query.Code("role", CalendarRoleCodeExtensions.FromCode),
                NameContains: query.Text("nameContains"),
                LatestStatus: query.Code("latestStatus", CalendarStatusCodeExtensions.FromCode),
                PageSize: query.Int("pageSize"),
                Cursor: query.Text("cursor"),
                IncludeTotal: query.Bool("includeTotal") ?? false
            ),
            static (call, query) => call.Jobs.Calendars.ListAsync(query, call.Ct),
            [
                new QueryParameterDoc(
                    "jobNamespace",
                    QueryParameterKind.String,
                    "Only this namespace's families and the shared ones in sys; omit for every namespace."
                ),
                new QueryParameterDoc("role", QueryParameterKind.String, "Exact calendar role as a kebab code.", CodeKind: "calendar-role"),
                new QueryParameterDoc(
                    "nameContains",
                    QueryParameterKind.String,
                    "A dotted kebab fragment matched anywhere in the calendar name."
                ),
                new QueryParameterDoc(
                    "latestStatus",
                    QueryParameterKind.String,
                    "Only the families whose latest version has this status, as a kebab code: draft lists the families with a version waiting to be published.",
                    CodeKind: "calendar-status"
                ),
                .. QueryParameterDocExtensions.PagingCore,
                .. QueryParameterDocExtensions.IncludeTotal,
            ]
        );
        reads
            .MapDetail(
                "/calendars/{jobNamespace}/{calendarName}",
                new("getCalendar", ActaPermissions.Read),
                "Read a calendar family's head: its current and latest versions and one definition",
                "Calendar",
                ActaApiResponseJsonContext.Relaxed.GetCalendarResponse,
                static async (http, call) =>
                    await call.Jobs.Calendars.GetAsync(
                        Key(http),
                        QueryReader.Bind(http.Request, static query => query.Long("version")),
                        call.Ct
                    )
                        is { } calendar
                        ? GetCalendarResponse.From(calendar)
                        : null
            )
            .WithQueryParameters([.. QueryParameterDocExtensions.CalendarVersion]);
        GetCalendarDetailEndpoint.Map(reads, Key);
        reads
            .MapList(
                "/calendars/{jobNamespace}/{calendarName}/versions",
                new("listCalendarVersions", ActaPermissions.Read),
                "List a calendar family's versions, newest first",
                ActaApiResponseJsonContext.Relaxed.ListCalendarVersionsResponse,
                static query => new ListCalendarVersionsQuery(
                    Key(query.Http),
                    query.Int("pageSize"),
                    query.Text("cursor"),
                    query.Bool("includeTotal") ?? false
                ),
                static async (call, query) =>
                    await FamilyExistsAsync(call, query.Calendar)
                        ? await call.Jobs.Calendars.ListVersionsAsync(query, call.Ct)
                        : throw new TargetNotFoundException("Calendar"),
                [.. QueryParameterDocExtensions.PagingCore, .. QueryParameterDocExtensions.IncludeTotal]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);
        reads
            .MapList(
                "/calendars/{jobNamespace}/{calendarName}/dependents",
                new("listCalendarDependents", ActaPermissions.Read),
                "List the schedules naming a calendar family, by path",
                ActaApiResponseJsonContext.Relaxed.ListCalendarDependentsResponse,
                static query => new ListCalendarDependentsQuery(
                    Key(query.Http),
                    query.Int("pageSize"),
                    query.Text("cursor"),
                    query.Bool("includeTotal") ?? false
                ),
                static async (call, query) =>
                    await FamilyExistsAsync(call, query.Calendar)
                        ? await call.Jobs.Calendars.ListDependentsAsync(query, call.Ct)
                        : throw new TargetNotFoundException("Calendar"),
                [.. QueryParameterDocExtensions.PagingCore, .. QueryParameterDocExtensions.IncludeTotal]
            )
            .ProducesProblem(StatusCodes.Status404NotFound);
        reads
            .MapDetail(
                "/calendars/{jobNamespace}/{calendarName}/preview",
                new("previewCalendar", ActaPermissions.Read),
                "Preview a calendar version beside the current one",
                "Calendar",
                ActaApiResponseJsonContext.Relaxed.PreviewCalendarResponse,
                static (http, call) =>
                    QueryReader.Bind(http.Request, static query =>
                        (
                            Version: query.Long("version"),
                            FromUtc: query.DateTime("fromUtc"),
                            Limit: query.PositiveInt("limit"),
                            TimeZoneId: query.Text("timeZoneId")
                        )
                    )
                        is { Version: { } version } preview
                        ? call.Jobs.Calendars.PreviewAsync(
                            Key(http),
                            version,
                            preview.FromUtc,
                            preview.Limit ?? 10,
                            Zone(preview.TimeZoneId),
                            call.Ct
                        )
                        : throw new InvalidQueryException("version is required.")
            )
            .WithQueryParameters([
                new QueryParameterDoc("version", QueryParameterKind.Long, "The version to forecast.", Required: true),
                new QueryParameterDoc("fromUtc", QueryParameterKind.Instant, "Forecast from this instant; omit for the database clock."),
                new QueryParameterDoc(
                    "limit",
                    QueryParameterKind.Int,
                    "How many instants or windows to forecast per version, at most 50: a larger value is clamped to 50.",
                    Minimum: 1,
                    Default: 10
                ),
                new QueryParameterDoc(
                    "timeZoneId",
                    QueryParameterKind.String,
                    "The zone a schedule would evaluate the calendar in; omit for UTC."
                ),
            ])
            // A version that cannot be evaluated answers a problem (RouteTable.Run).
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        controls
            .MapPost(
                "/calendars/{jobNamespace}/{calendarName}/drafts",
                async Task<IResult> (HttpContext http, IJobs jobs, CancellationToken ct) =>
                {
                    CalendarLookup calendar;
                    try
                    {
                        calendar = Key(http);
                    }
                    catch (MalformedRouteKeyException ex)
                    {
                        return RouteTable.BadRequest(ex.Message);
                    }

                    var (body, error) = await ControlEndpointValidation.ReadJsonBodyAsync(
                        http,
                        ActaApiJsonContext.Relaxed.SaveCalendarDraftRequest,
                        required: true,
                        ct
                    );
                    if (error is not null)
                    {
                        return error;
                    }

                    var reason = body!.ReasonMessage?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
                    if (reason is not null && ControlEndpointValidation.ValidateReasonLength(reason, options) is { } reasonError)
                    {
                        return reasonError;
                    }

                    if (body.Definition.ValueKind != JsonValueKind.Object)
                    {
                        return ControlEndpointValidation.Problem(
                            StatusCodes.Status400BadRequest,
                            "Invalid calendar request.",
                            "definition must be a JSON object."
                        );
                    }

                    try
                    {
                        var response = await jobs.AsOperator(http)
                            .Calendars.SaveDraftAsync(
                                calendar,
                                body.Role,
                                body.Definition.GetRawText(),
                                body.ExpectedLatestVersion,
                                reason,
                                ct
                            );
                        var statusCode = response.Action switch
                        {
                            ControlAction.Applied => StatusCodes.Status201Created,
                            ControlAction.AlreadyInState => StatusCodes.Status200OK,
                            ControlAction.Rejected or ControlAction.VersionConflict => StatusCodes.Status409Conflict,
                            _ => throw new InvalidOperationException($"Unexpected control action '{response.Action}'."),
                        };
                        return RouteTable.Json(response, ActaApiResponseJsonContext.Relaxed.SaveCalendarDraftResponse, statusCode);
                    }
                    catch (CalendarDefinitionException ex)
                    {
                        // The facade throws for a definition that does not compile; the wire answers 422 with its problems.
                        return RouteTable.Json(
                            new SaveCalendarDraftResponse(ControlAction.Rejected, null, null, ex.Problems),
                            ActaApiResponseJsonContext.Relaxed.SaveCalendarDraftResponse,
                            StatusCodes.Status422UnprocessableEntity
                        );
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidQueryException)
                    {
                        return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid calendar request.", ex.Message);
                    }
                }
            )
            .WithMetadata(new ActaOperationAttribute("saveCalendarDraft", ActaPermissions.Admin))
            .AcceptsJson<SaveCalendarDraftRequest>()
            .WithSummary("Save a calendar definition as the family's next draft version")
            .Produces<SaveCalendarDraftResponse>(StatusCodes.Status201Created)
            .Produces<SaveCalendarDraftResponse>(StatusCodes.Status200OK)
            .Produces<SaveCalendarDraftResponse>(StatusCodes.Status409Conflict)
            .Produces<SaveCalendarDraftResponse>(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        controls
            .MapCommand(
                "/calendars/{jobNamespace}/{calendarName}/publish",
                new("publishCalendar", ActaPermissions.Admin),
                "Publish a draft as the family's current version and retime the schedules bound to it",
                options,
                ActaApiJsonContext.Relaxed.PublishCalendarRequest,
                ActaApiResponseJsonContext.Relaxed.PublishCalendarResponse,
                "Invalid calendar request.",
                [StatusCodes.Status200OK, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict],
                Key,
                static (call, calendar) =>
                    call.Jobs.Calendars.PublishAsync(
                        calendar,
                        call.Body!.CandidateVersion
                            ?? throw new InvalidControlException("Invalid calendar request.", "candidateVersion is required."),
                        call.Body.ExpectedCurrentVersion,
                        call.Body.OverdueDecision,
                        call.ReasonMessage,
                        call.Ct
                    ),
                bodyRequired: true
            )
            // A bound schedule whose availability windows cannot be satisfied against the candidate answers 422.
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        controls.MapCommand(
            "/calendars/{jobNamespace}/{calendarName}/archive",
            new("archiveCalendar", ActaPermissions.Admin),
            "Archive the family's current version",
            options,
            ActaApiJsonContext.Relaxed.ArchiveCalendarRequest,
            ActaApiResponseJsonContext.Relaxed.ArchiveCalendarResponse,
            "Invalid calendar request.",
            [StatusCodes.Status200OK, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict],
            Key,
            static (call, calendar) =>
                call.Jobs.Calendars.ArchiveAsync(calendar, call.Body!.ExpectedCurrentVersion, call.ReasonMessage, call.Ct),
            bodyRequired: true
        );
    }

    /// <summary>
    /// Whether the family exists, which it does exactly when it has a version: a list answers an empty page for an unknown
    /// family, and the route answers 404.
    /// </summary>
    private static async ValueTask<bool> FamilyExistsAsync(ReadCall call, CalendarLookup calendar) =>
        (await call.Jobs.Calendars.ListVersionsAsync(new ListCalendarVersionsQuery(calendar, PageSize: 1), call.Ct)).Items.Count > 0;

    /// <summary>The route's family; its namespace may be <c>sys</c>, which holds the shared families, and its calendar name may not.</summary>
    private static CalendarLookup Key(HttpContext http)
    {
        try
        {
            return new(
                HttpBoundaryValidation.CanonicalizeName(RouteKeys.Value(http, "jobNamespace"), "jobNamespace"),
                HttpBoundaryValidation.CanonicalizeName(
                    RouteKeys.Value(http, "calendarName"),
                    "calendarName",
                    HttpBoundaryValidation.ExtendedNameMaxLength,
                    reserveSystem: true
                )
            );
        }
        catch (ArgumentException ex)
        {
            throw new MalformedRouteKeyException(ex.Message);
        }
    }

    /// <summary>The zone id as given; one the runtime does not know is caller input, the 400, where the facade would throw its lookup failure.</summary>
    private static string? Zone(string? timeZoneId) =>
        timeZoneId is null || TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out _)
            ? timeZoneId
            : throw new InvalidQueryException($"timeZoneId '{timeZoneId}' is not a known time zone.");
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.AspNetCore;

/// <summary>
/// The route shapes a group's table is written in. Every API and dashboard route funnels through two Request Delegate
/// Generator call sites here so the generator emits one thunk per shape while preserving endpoint filters and AOT.
/// </summary>
internal static class RouteTable
{
    private static readonly string[] GetVerb = [HttpMethods.Get];
    private static readonly string[] PostVerb = [HttpMethods.Post];
    private static readonly string[] PutVerb = [HttpMethods.Put];
    private static readonly string[] DeleteVerb = [HttpMethods.Delete];

    public static RouteHandlerBuilder MapGetRoute(
        this RouteGroupBuilder group,
        string pattern,
        Func<HttpContext, IJobs, CancellationToken, Task<IResult>> handler
    ) => MapRoute(group, pattern, GetVerb, handler);

    public static RouteHandlerBuilder MapPostRoute(
        this RouteGroupBuilder group,
        string pattern,
        Func<HttpContext, IJobs, CancellationToken, Task<IResult>> handler
    ) => MapRoute(group, pattern, PostVerb, handler);

    public static RouteHandlerBuilder MapPutRoute(
        this RouteGroupBuilder group,
        string pattern,
        Func<HttpContext, IJobs, CancellationToken, Task<IResult>> handler
    ) => MapRoute(group, pattern, PutVerb, handler);

    public static RouteHandlerBuilder MapDeleteRoute(
        this RouteGroupBuilder group,
        string pattern,
        Func<HttpContext, IJobs, CancellationToken, Task<IResult>> handler
    ) => MapRoute(group, pattern, DeleteVerb, handler);

    /// <summary>Maps a GET page/asset route for <c>Acta.Dashboard</c> through the shared RDG site, without injecting <see cref="IJobs"/>.</summary>
    internal static RouteHandlerBuilder MapGetPage(this RouteGroupBuilder group, string pattern, Func<HttpContext, IResult> handler) =>
        MapHttpMethods(group, pattern, GetVerb, http => ValueTask.FromResult(handler(http)));

    /// <summary>Maps an any-verb catch-all route for <c>Acta.Dashboard</c> through the single shared <c>Map</c> RDG site.</summary>
    internal static RouteHandlerBuilder MapAnyPage(this RouteGroupBuilder group, string pattern, Func<HttpContext, IResult> handler) =>
        group.Map(pattern, (HttpContext http) => handler(http));

    private static RouteHandlerBuilder MapRoute(
        RouteGroupBuilder group,
        string pattern,
        string[] methods,
        Func<HttpContext, IJobs, CancellationToken, Task<IResult>> handler
    ) =>
        MapHttpMethods(group, pattern, methods, http => new ValueTask<IResult>(
            handler(http, http.RequestServices.GetRequiredService<IJobs>(), http.RequestAborted)
        ));

    private static RouteHandlerBuilder MapHttpMethods(
        RouteGroupBuilder group,
        string pattern,
        string[] methods,
        Func<HttpContext, ValueTask<IResult>> handler
    ) => group.MapMethods(pattern, methods, (HttpContext http) => handler(http));

    /// <summary>
    /// One page of a list: a malformed filter or cursor is the 400, and an unreachable database the 503. A list under a
    /// target, or one whose filter names one, declares the 404 itself.
    /// </summary>
    public static RouteHandlerBuilder MapList<TQuery, TResponse>(
        this RouteGroupBuilder group,
        string pattern,
        ActaOperationAttribute operation,
        string summary,
        JsonTypeInfo<TResponse> json,
        Func<QueryReader, TQuery> bind,
        Func<ReadCall, TQuery, Task<TResponse>> list,
        params QueryParameterDoc[] parameters
    )
        where TResponse : IPagedResponse<object> =>
        group
            .MapGetRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                Run(async () => Json(await list(new ReadCall(jobs, ct), QueryReader.Bind(http.Request, bind)), json))
            )
            .WithMetadata(operation)
            .WithSummary(summary)
            .Produces<TResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithQueryParameters(parameters);

    /// <summary>
    /// One thing by its route key, or by a query that names it: a key or value that cannot name one is the 400, one that
    /// names nothing the 404, and an unreachable database the 503.
    /// </summary>
    public static RouteHandlerBuilder MapDetail<TDetail>(
        this RouteGroupBuilder group,
        string pattern,
        ActaOperationAttribute operation,
        string summary,
        string entity,
        JsonTypeInfo<TDetail> json,
        Func<HttpContext, ReadCall, Task<TDetail?>> read
    )
        where TDetail : class =>
        group
            .MapGetRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                Run(async () => await read(http, new ReadCall(jobs, ct)) is { } detail ? Json(detail, json) : NotFound(entity))
            )
            .WithMetadata(operation)
            .WithSummary(summary)
            .Produces<TDetail>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// One payload by its route keys, served as the body itself (<see cref="RawPayload"/>): a key that cannot name one is
    /// the 400, one that names nothing the 404, and an unreachable database the 503.
    /// </summary>
    public static RouteHandlerBuilder MapPayload(
        this RouteGroupBuilder group,
        string pattern,
        ActaOperationAttribute operation,
        string summary,
        Func<HttpContext, ReadCall, Task<JobPayload?>> read
    ) =>
        group
            .MapGetRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                Run(async () => RawPayload.Serve(http, await read(http, new ReadCall(jobs, ct))))
            )
            .WithMetadata(operation)
            .WithSummary(summary)
            .ProducesPayload()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// A target's tags: the paged list, and the controls that upsert and remove one tag by its name. A
    /// target the resolver cannot build is caller input and answers 400; an addressable one that is not there answers 404,
    /// on the list when <paramref name="exists"/> finds no target through its facade, and on a mutation with the control
    /// envelope. Each reads the database, so an unreachable one is the 503.
    /// </summary>
    public static void MapTags(
        this RouteGroupBuilder reads,
        RouteGroupBuilder controls,
        string pattern,
        string entity,
        string writePermission,
        Func<HttpContext, TagTarget> target,
        Func<HttpContext, ReadCall, ValueTask<bool>> exists
    )
    {
        // One operation serves the tags of several owners, so each id puts the owner before the subject.
        var owner = char.ToUpperInvariant(entity[0]) + entity[1..];
        reads
            .MapGetRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                TagRoutes.ListAsync(http, new ReadCall(jobs, ct), () => target(http), exists)
            )
            .WithMetadata(new ActaOperationAttribute($"list{owner}Tags", ActaPermissions.Read))
            .WithSummary($"List the {entity}'s tags")
            .Produces<ListTagsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithQueryParameters([.. QueryParameterDocExtensions.PagingCore, .. QueryParameterDocExtensions.IncludeTotal]);

        controls
            .MapPutRoute(pattern + "/{tagName}", (HttpContext http, IJobs jobs, CancellationToken ct) =>
                TagRoutes.UpsertAsync(http, jobs, () => target(http), RouteKeys.Value(http, "tagName"), ct)
            )
            .WithMetadata(new ActaOperationAttribute($"upsert{owner}Tag", writePermission))
            .AcceptsJson<UpsertTagRequest>(optional: true)
            .WithSummary($"Add or update one tag on the {entity}")
            .Produces<UpsertTagResponse>(StatusCodes.Status200OK)
            .Produces<UpsertTagResponse>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        controls
            .MapDeleteRoute(pattern + "/{tagName}", (HttpContext http, IJobs jobs, CancellationToken ct) =>
                TagRoutes.RemoveAsync(http, jobs, () => target(http), RouteKeys.Value(http, "tagName"), ct)
            )
            .WithMetadata(new ActaOperationAttribute($"remove{owner}Tag", writePermission))
            .WithSummary($"Remove one tag from the {entity}")
            .Produces<RemoveTagResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces<RemoveTagResponse>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>
    /// A control verb on the target <paramref name="key"/> resolves from the route. It reads the verb's JSON body behind
    /// the confirmation every control passes (optional unless <paramref name="bodyRequired"/>, so a bare POST acts with
    /// defaults), trims and caps its reason, and answers with the verb's response at its outcome's status (<see cref="Control"/>),
    /// one of <paramref name="statuses"/>. An argument the facade rejects is caller input, a 400 under <paramref name="invalidTitle"/>.
    /// </summary>
    public static RouteHandlerBuilder MapCommand<TKey, TBody, TResponse>(
        this RouteGroupBuilder controls,
        string pattern,
        ActaOperationAttribute operation,
        string summary,
        ActaEndpointOptions options,
        JsonTypeInfo<TBody> body,
        JsonTypeInfo<TResponse> response,
        string invalidTitle,
        int[] statuses,
        Func<HttpContext, TKey> key,
        Func<ControlCall<TBody>, TKey, Task<TResponse>> apply,
        bool bodyRequired = false
    )
        where TBody : class, IControlRequest
        where TResponse : IControlResponse =>
        DeclareControl<TBody, TResponse>(
            controls.MapPostRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                ControlAsync(
                    new ControlCall<TBody>(http, jobs, null, null, ct),
                    options,
                    body,
                    response,
                    bodyRequired,
                    invalidTitle,
                    key,
                    apply
                )
            ),
            operation,
            summary,
            !bodyRequired,
            statuses
        );

    /// <summary>
    /// A PUT of the target's fields: <see cref="MapCommand"/> with a required body, which replaces them whole, so a member
    /// the body leaves out is cleared, or refused where the body's record requires it.
    /// </summary>
    public static RouteHandlerBuilder MapUpdate<TKey, TBody, TResponse>(
        this RouteGroupBuilder controls,
        string pattern,
        ActaOperationAttribute operation,
        string summary,
        ActaEndpointOptions options,
        JsonTypeInfo<TBody> body,
        JsonTypeInfo<TResponse> response,
        string invalidTitle,
        int[] statuses,
        Func<HttpContext, TKey> key,
        Func<ControlCall<TBody>, TKey, Task<TResponse>> apply
    )
        where TBody : class, IControlRequest
        where TResponse : IControlResponse =>
        DeclareControl<TBody, TResponse>(
            controls.MapPutRoute(pattern, (HttpContext http, IJobs jobs, CancellationToken ct) =>
                ControlAsync(new ControlCall<TBody>(http, jobs, null, null, ct), options, body, response, true, invalidTitle, key, apply)
            ),
            operation,
            summary,
            optional: false,
            statuses
        );

    private static RouteHandlerBuilder DeclareControl<TBody, TResponse>(
        RouteHandlerBuilder route,
        ActaOperationAttribute operation,
        string summary,
        bool optional,
        int[] statuses
    )
        where TBody : notnull
        where TResponse : notnull
    {
        // Beside its body's answers, a control checks its confirmation and its route key, the 400, and writes the
        // database, the 503.
        route
            .WithMetadata(operation)
            .AcceptsJson<TBody>(optional)
            .WithSummary(summary)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        foreach (var code in statuses)
        {
            route.Produces<TResponse>(code);
        }
        return route;
    }

    // The request arrives as a call with no body yet; the verb gets it back with the body read, its reason capped, and
    // its jobs facade acting as the request's operator.
    private static async Task<IResult> ControlAsync<TKey, TBody, TResponse>(
        ControlCall<TBody> request,
        ActaEndpointOptions options,
        JsonTypeInfo<TBody> json,
        JsonTypeInfo<TResponse> responseJson,
        bool bodyRequired,
        string invalidTitle,
        Func<HttpContext, TKey> key,
        Func<ControlCall<TBody>, TKey, Task<TResponse>> apply
    )
        where TBody : class, IControlRequest
        where TResponse : IControlResponse
    {
        var (http, ct) = (request.Http, request.Ct);
        TKey target;
        try
        {
            target = key(http);
        }
        catch (MalformedRouteKeyException ex)
        {
            return BadRequest(ex.Message);
        }

        var (body, error) = await ControlEndpointValidation.ReadJsonBodyAsync(http, json, bodyRequired, ct);
        if (error is not null)
        {
            return error;
        }

        var reason = body?.ReasonMessage?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        if (reason is not null && ControlEndpointValidation.ValidateReasonLength(reason, options) is { } reasonError)
        {
            return reasonError;
        }

        try
        {
            return await request.Jobs.ControlAsOperatorAsync(http, invalidTitle, responseJson, acting =>
                apply(new ControlCall<TBody>(http, acting, body, reason, ct), target)
            );
        }
        catch (InvalidControlException ex)
        {
            return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, ex.Title, ex.Message);
        }
    }

    /// <summary>
    /// A control verb called on the jobs facade as the request's operator (<see cref="AsOperator"/>), answered at its
    /// outcome's status (<see cref="Control{TResponse}"/>). An argument the facade refuses, the operator's name among them,
    /// is caller input, a 400 under <paramref name="invalidTitle"/>.
    /// </summary>
    public static async Task<IResult> ControlAsOperatorAsync<TResponse>(
        this IJobs jobs,
        HttpContext http,
        string invalidTitle,
        JsonTypeInfo<TResponse> json,
        Func<IJobs, Task<TResponse>> verb
    )
        where TResponse : IControlResponse
    {
        try
        {
            return Control(await verb(jobs.AsOperator(http)), json);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidQueryException)
        {
            return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, invalidTitle, ex.Message);
        }
        catch (ScheduleEvaluationException ex)
        {
            // A bound schedule cannot be evaluated against the candidate calendar (for example, non-intersecting availability windows).
            return Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Evaluation failed.",
                detail: ex.Message,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.21"
            );
        }
    }

    /// <summary>Writes <paramref name="value"/> as relaxed-escaped UTF-8 JSON directly to the response <c>PipeWriter</c>.</summary>
    public static IResult Json<T>(T value, JsonTypeInfo<T> json, int statusCode = StatusCodes.Status200OK) =>
        new RelaxedJsonBody<T>(value, json, statusCode);

    /// <summary>A control response, serialized through <paramref name="json"/> at its outcome's status (<see cref="ControlStatus"/>).</summary>
    public static IResult Control<TResponse>(TResponse response, JsonTypeInfo<TResponse> json)
        where TResponse : IControlResponse => Json(response, json, statusCode: ControlStatus(response.Action));

    private sealed class RelaxedJsonBody<T>(T value, JsonTypeInfo<T> json, int statusCode)
        : IResult,
            IStatusCodeHttpResult,
            IValueHttpResult
    {
        public int? StatusCode => statusCode;

        public object? Value => value;

        public Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            using (var writer = new Utf8JsonWriter(response.BodyWriter, ActaApiResponseJsonContext.RelaxedWriterOptions))
            {
                JsonSerializer.Serialize(writer, value, json);
            }

            return response.BodyWriter.FlushAsync(httpContext.RequestAborted).AsTask();
        }
    }

    /// <summary>
    /// The status every control answers its outcome with: Applied and AlreadyInState (the target was already as asked) 200,
    /// Accepted (parked for the next pass to apply) 202, Rejected and VersionConflict (the target's state or a stale
    /// expected version) 409, and NotFound 404. A verb answers only the outcomes its documentation lists, and its route
    /// declares only their statuses.
    /// </summary>
    public static int ControlStatus(ControlAction action) =>
        action switch
        {
            ControlAction.Applied or ControlAction.AlreadyInState => StatusCodes.Status200OK,
            ControlAction.Accepted => StatusCodes.Status202Accepted,
            ControlAction.Rejected or ControlAction.VersionConflict => StatusCodes.Status409Conflict,
            ControlAction.NotFound => StatusCodes.Status404NotFound,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unexpected control action."),
        };

    /// <summary>
    /// Only the typed validation exceptions are caller errors; anything else, a plain ArgumentException from a
    /// server-side bug included, falls through to the group's sanitized 500.
    /// </summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ActaException ex) when (ex is InvalidPageCursorException or InvalidQueryException or MalformedRouteKeyException)
        {
            return BadRequest(ex.Message);
        }
        catch (TargetNotFoundException ex)
        {
            return NotFound(ex.Entity, ex.Detail);
        }
        catch (RouteConflictException ex)
        {
            return ControlEndpointValidation.Problem(StatusCodes.Status409Conflict, ex.Title, ex.Message);
        }
        catch (OutboxSourceNotLocalException ex)
        {
            // A placement constraint, not a fault. The message names the namespace and where the listing runs.
            return ControlEndpointValidation.Problem(
                StatusCodes.Status409Conflict,
                "Quarantine listing unavailable on this host.",
                ex.Message
            );
        }
        catch (CalendarUnavailableException ex)
        {
            // The schedule exists; a calendar it names has no published version. The message names the calendar and where it was looked for.
            return ControlEndpointValidation.Problem(StatusCodes.Status409Conflict, "Calendar not available.", ex.Message);
        }
        catch (ScheduleEvaluationException ex)
        {
            // The schedule or the calendar version exists and cannot be evaluated. The message is the source's own and says why.
            // The framework's own type for a 422 names the WebDAV RFC; every other problem here names RFC 9110.
            return Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Evaluation failed.",
                detail: ex.Message,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.21"
            );
        }
    }

    /// <summary>
    /// The job a filter names, by its internal id so the list does not look it up again, or null with no filter; a filter
    /// naming no job is the 404.
    /// </summary>
    public static async ValueTask<JobLookup?> JobIdAsync(this ReadCall call, JobLookup? job) =>
        job is { } lookup
            ? JobLookup.ById((await call.Jobs.GetIdAsync(lookup, call.Ct))?.JobId ?? throw new TargetNotFoundException("Job"))
            : (JobLookup?)null;

    /// <summary>
    /// The jobs facade as the request's authenticated principal, whose name every control verb then records as the
    /// operator. The name is never read from the body; a request with no principal, or with one no handler
    /// authenticated, records none.
    /// </summary>
    public static IJobs AsOperator(this IJobs jobs, HttpContext http) =>
        jobs.As(http.User?.Identity is { IsAuthenticated: true, Name: var name } ? name : null);

    public static IResult BadRequest(string? detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request.", detail: detail);

    /// <summary>
    /// The reasonCode of a ref addressed to another ledger, which <see cref="ApiFilters.ErrorBackstop"/> answers, and of a
    /// request for a ledger this host is not and sends nothing on to, which <see cref="LedgerSender"/> answers.
    /// </summary>
    public const string LedgerMismatchReasonCode = "ledger-mismatch";

    /// <summary>The reasonCode of a request that names no ledger on a host whose ledger has a name, which <see cref="LedgerSender"/> answers.</summary>
    public const string LedgerRequiredReasonCode = "ledger-required";

    /// <summary>The reasonCode of the 502 for a ledger this host sent a request on to and got no answer from.</summary>
    public const string LedgerUnreachableReasonCode = "ledger-unreachable";

    /// <summary>
    /// The entity is named at every call site: one shared noun would answer every other route with the wrong one. A job
    /// route passes its lookup's <see cref="JobLookup.NotFoundHint"/> as the detail.
    /// </summary>
    public static IResult NotFound(string entity, string? detail = null) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"{entity} not found.", detail: detail);
}

/// <summary>
/// One control request as a route table's verb sees it: the parsed body, its trimmed and capped reason, and the jobs
/// facade as the request's operator (<see cref="RouteTable.AsOperator"/>).
/// </summary>
internal sealed class ControlCall<TBody>
    where TBody : class
{
    public readonly HttpContext Http;
    public readonly IJobs Jobs;
    public readonly TBody? Body;
    public readonly string? ReasonMessage;
    public readonly CancellationToken Ct;

    public ControlCall(HttpContext Http, IJobs Jobs, TBody? Body, string? ReasonMessage, CancellationToken Ct)
    {
        this.Http = Http;
        this.Jobs = Jobs;
        this.Body = Body;
        this.ReasonMessage = ReasonMessage;
        this.Ct = Ct;
    }
}

/// <summary>What a route table's reads use: the jobs facade, which resolves a job ref and reaches the other groups.</summary>
internal sealed class ReadCall
{
    public readonly IJobs Jobs;
    public readonly CancellationToken Ct;

    public ReadCall(IJobs Jobs, CancellationToken Ct)
    {
        this.Jobs = Jobs;
        this.Ct = Ct;
    }
}

/// <summary>
/// The tag subresource over <see cref="ITags"/>, behind every group's tag routes. One rule decides the target's
/// answer: a target this API cannot address, a catalog identifier or an entity ref alike, is malformed input and
/// answers 400, read or mutation; so 404 says only that an addressable target is not there or a mutation matched
/// no row. Every resolver therefore reports a target it cannot build as <see cref="ArgumentException"/>, or as
/// <see cref="MalformedRouteKeyException"/> for a ref the route carries.
/// </summary>
internal static class TagRoutes
{
    /// <summary>
    /// One page of the target's tags. <see cref="ITags.ListAsync"/> answers an empty page for a target that is not there,
    /// so the target is found through its own facade first, and only a target found is listed.
    /// </summary>
    public static Task<IResult> ListAsync(
        HttpContext http,
        ReadCall call,
        Func<TagTarget> resolve,
        Func<HttpContext, ReadCall, ValueTask<bool>> exists
    ) =>
        RouteTable.Run(async () =>
        {
            var paging = QueryReader.Bind(http.Request, static query =>
                (PageSize: query.Int("pageSize"), Cursor: query.Text("cursor"), IncludeTotal: query.Bool("includeTotal"))
            );
            TagTarget target;
            bool found;
            try
            {
                // The resolver and the facade that finds the target both canonicalize identifiers, and either can
                // report one this API cannot address; that is caller input, so it is the 400 and never a miss.
                target = resolve();
                found = await exists(http, call);
            }
            catch (ArgumentException ex)
            {
                return InvalidTarget(ex.Message);
            }
            catch (MalformedRouteKeyException ex)
            {
                return InvalidTarget(ex.Message);
            }

            if (!found)
            {
                return NotFound();
            }

            var page = await call.Jobs.Tags.ListAsync(
                new ListTagsQuery(target, paging.PageSize, paging.Cursor, paging.IncludeTotal ?? false),
                call.Ct
            );
            return RouteTable.Json(page, ActaApiResponseJsonContext.Relaxed.ListTagsResponse);
        });

    /// <summary>The upsert of the tag the route names, normalized as every tag name is, to the body's optional value.</summary>
    public static async Task<IResult> UpsertAsync(
        HttpContext http,
        IJobs jobs,
        Func<TagTarget> resolve,
        string tagName,
        CancellationToken ct
    )
    {
        var (body, bodyError) = await ControlEndpointValidation.ReadJsonBodyAsync(
            http,
            ActaApiJsonContext.Relaxed.UpsertTagRequest,
            required: false,
            ct
        );
        return bodyError
            ?? await MutateAsync(
                resolve,
                target => jobs.AsOperator(http).Tags.UpsertAsync(target, new TagInput(tagName, body?.Value), ct: ct),
                ActaApiResponseJsonContext.Relaxed.UpsertTagResponse
            );
    }

    public static Task<IResult> RemoveAsync(HttpContext http, IJobs jobs, Func<TagTarget> resolve, string tagName, CancellationToken ct) =>
        MutateAsync(
            resolve,
            target => jobs.AsOperator(http).Tags.RemoveAsync(target, tagName, ct: ct),
            ActaApiResponseJsonContext.Relaxed.RemoveTagResponse
        );

    // A tag write is a control verb: it answers with its response on 404 exactly as on 200.
    private static async Task<IResult> MutateAsync<T>(Func<TagTarget> resolve, Func<TagTarget, Task<T>> apply, JsonTypeInfo<T> info)
        where T : ITagMutationResponse
    {
        try
        {
            var response = await apply(resolve());
            return RouteTable.Json(response, info, statusCode: RouteTable.ControlStatus(response.Action));
        }
        catch (ArgumentException ex)
        {
            return InvalidTarget(ex.Message);
        }
        catch (MalformedRouteKeyException ex)
        {
            return InvalidTarget(ex.Message);
        }
    }

    private static IResult InvalidTarget(string message) =>
        ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid tag or tag target.", message);

    /// <summary>
    /// A list has no control envelope to answer with - its 200 is the page of tags - so an unknown target
    /// there is the plain problem document every other read returns.
    /// </summary>
    private static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found.");
}

/// <summary>
/// A payload served as the HTTP body itself, never truncated: always streamed as <c>application/octet-stream</c>
/// with its format id in <see cref="FormatHeader"/> (1 for UTF-8 JSON bytes, 2 for raw bytes, 128 to 255 for
/// custom formats), and no payload as 204.
/// </summary>
internal static class RawPayload
{
    public const string FormatHeader = "X-Acta-Payload-Format";

    public const string BinaryContentType = "application/octet-stream";

    public static IResult Serve(HttpContext http, JobPayload? payload)
    {
        if (payload is not { IsNone: false } stored)
        {
            return Results.NoContent();
        }

        http.Response.Headers[FormatHeader] = stored.Format.Id.ToString(CultureInfo.InvariantCulture);

        // The bytes are the application's own, markup among them: no browser is to guess a type for them.
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(stored.Data, BinaryContentType);
    }

    /// <summary>Declares a payload read: raw payload bytes as application/octet-stream with its format header, and 204 for none.</summary>
    public static RouteHandlerBuilder ProducesPayload(this RouteHandlerBuilder route) =>
        route
            .Produces(StatusCodes.Status200OK, responseType: null, BinaryContentType)
            .Produces(StatusCodes.Status204NoContent)
            .WithDescription(
                "The stored payload bytes as application/octet-stream with its format id in "
                    + $"{FormatHeader} (1 for JSON UTF-8 bytes, 2 for raw bytes, 128 to 255 for custom formats)."
            )
            .WithMetadata(
                new ResponseHeaderDoc(
                    FormatHeader,
                    "The payload's format id: 1 for JSON (UTF-8 bytes), 2 for raw bytes, or 128 to 255 for an application-defined format."
                )
            );
}

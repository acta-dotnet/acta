using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.Tests.Contracts;

// The document's error examples, each the body the host answered to a request that provoked the error, so every one is a
// problem document or a control's response the server writes. Only the provoking requests are written here: each status
// has its ways to reach it, tried in order, and a route that declares a status none of them reaches fails the generation.
internal static partial class OpenApiExamples
{
    /// <summary>
    /// The mount the errors are provoked on: a documented mount's routes carry the body declaration the generator reads,
    /// which in a serving host answers a wrong content type before the route does.
    /// </summary>
    public const string ErrorsMount = "/probe-errors";

    /// <summary>The mount whose every route checks a permission the caller does not hold, so each answers its 403.</summary>
    public const string DeniedMount = "/probe-denied";

    /// <summary>The value no route key can name: a space is in no name, key, or ref.</summary>
    private const string Malformed = "bad key";

    /// <summary>The members a stale-version conflict sets to a version the staged fakes never hold.</summary>
    private static readonly string[] VersionMembers = ["expectedVersion", "expectedLatestVersion", "expectedCurrentVersion"];

    /// <summary>The query filters that name a job or a worker, which answer 404 for one that does not exist.</summary>
    private static readonly string[] RefFilters = ["jobRef", "parentJobRef", "lineageRootJobRef", "workerRef"];

    /// <summary>
    /// For every route below <paramref name="apiRoot"/> and each error status it documents with a body, what the host
    /// answered the first request that provoked it, keyed by the route's operation id and the status.
    /// </summary>
    public static async Task<Dictionary<(string Operation, string Status), JsonNode>> CaptureErrorsAsync(
        WebApplication app,
        string apiRoot,
        FacadeFaults faults
    )
    {
        var root = apiRoot + ActaEndpointRouteBuilderExtensions.ApiVersionSegment;
        var errorsRoot = ErrorsMount + "/api" + ActaEndpointRouteBuilderExtensions.ApiVersionSegment;
        var cap = app.Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;
        var client = app.GetTestClient();
        var errors = new Dictionary<(string Operation, string Status), JsonNode>();
        var unprovoked = new List<string>();
        foreach (var (key, endpoint) in Routes(app, root))
        {
            var space = key.IndexOf(' ', StringComparison.Ordinal);
            var (method, path) = (key[..space], key[(space + 1)..]);
            var operation = endpoint.Metadata.GetMetadata<ActaOperationAttribute>()!.OperationId;
            foreach (
                var declared in endpoint
                    .Metadata.OfType<IProducesResponseTypeMetadata>()
                    .Where(produces => produces.StatusCode >= 400 && produces.Type is { } type && type != typeof(void))
                    .GroupBy(produces => produces.StatusCode)
            )
            {
                var mediaTypes = declared.SelectMany(produces => produces.ContentTypes).ToHashSet(StringComparer.Ordinal);
                var answers = new List<string>();
                JsonNode? provoked = null;
                foreach (var attempt in Attempts(declared.Key, endpoint, cap))
                {
                    var url = (attempt.Root ?? errorsRoot) + Url(path, endpoint, attempt.Values, attempt.OmitRequiredQuery, attempt.Query);
                    var body = attempt.Body(Requests.TryGetValue(key, out var accepted) ? accepted.Trim() : null);
                    faults.Fault = attempt.Fault;
                    (HttpStatusCode Status, string MediaType, string Text) answer;
                    try
                    {
                        answer = await SendAsync(client, method, url, body, attempt.ContentType, attempt.Confirm, attempt.Ledger);
                    }
                    finally
                    {
                        faults.Fault = FacadeFault.None;
                    }

                    if ((int)answer.Status == declared.Key && mediaTypes.Contains(answer.MediaType))
                    {
                        provoked = JsonNode.Parse(answer.Text);
                        break;
                    }
                    answers.Add($"{attempt.Label}: {(int)answer.Status} {answer.MediaType}");
                }

                if (provoked is null)
                {
                    unprovoked.Add($"{key} declares {declared.Key}, and no request provokes it: {string.Join("; ", answers)}.");
                    continue;
                }
                errors[(operation, declared.Key.ToString(CultureInfo.InvariantCulture))] = provoked;
            }
        }
        return unprovoked.Count == 0 ? errors : throw new InvalidOperationException(string.Join("\n", unprovoked));
    }

    /// <summary>
    /// One request to try for an error: route keys and query values set over the example's, the example's body changed
    /// or replaced, on another mount, without the confirmation, with the facades failing, or for a named ledger.
    /// </summary>
    private sealed record Attempt(string Label)
    {
        public IReadOnlyDictionary<string, string>? Values { get; init; }

        public IReadOnlyDictionary<string, string>? Query { get; init; }

        public bool OmitRequiredQuery { get; init; }

        public Func<string?, string?> Body { get; init; } = body => body;

        public string ContentType { get; init; } = "application/json";

        public bool Confirm { get; init; } = true;

        public string? Root { get; init; }

        public FacadeFault Fault { get; init; }

        public string? Ledger { get; init; }
    }

    // The ways to each status, in the order tried. A malformed route key, an empty body, a malformed or missing query value,
    // a call without its confirmation, then a query parameter the route does not declare are the 400; a target the staged fakes know as missing, by route key or filter,
    // the 404; one they know as rejected, a stale expected version, or a rejected namespace in the body the 409. An unreachable
    // database is the 503, then the same with a ledger named, whose row a route that reads nothing else reads to judge the name.
    private static IEnumerable<Attempt> Attempts(int status, RouteEndpoint endpoint, int cap)
    {
        var keys = endpoint.RoutePattern.Parameters.Select(parameter => parameter.Name).ToList();
        var body = endpoint.Metadata.GetMetadata<RequestBodyDoc>();
        var query = endpoint.Metadata.OfType<QueryParameterDoc>().ToList();
        switch (status)
        {
            case 400:
                foreach (var key in keys)
                {
                    yield return new($"{key} {Malformed}") { Values = One(key, Malformed) };
                }
                if (body is not null)
                {
                    yield return new("an empty object") { Body = _ => "{}" };
                }
                foreach (var parameter in query.OrderBy(QueryRank))
                {
                    yield return new($"{parameter.Name} {Malformed}") { Query = One(parameter.Name, Malformed) };
                }
                if (query.Any(parameter => parameter.Required))
                {
                    yield return new("no required query") { OmitRequiredQuery = true };
                }
                yield return new("unconfirmed") { Confirm = false, Body = _ => null };
                yield return new("a query parameter it does not declare") { Query = One("notDeclared", "1") };
                break;
            case 403:
                yield return new("no permission") { Root = DeniedMount + "/api" + ActaEndpointRouteBuilderExtensions.ApiVersionSegment };
                break;
            case 404:
                foreach (var key in keys)
                {
                    if (Missing(key) is { } missing)
                    {
                        yield return new($"{key} missing") { Values = One(key, missing) };
                    }
                }
                foreach (var parameter in query.Where(parameter => RefFilters.Contains(parameter.Name)))
                {
                    yield return new($"{parameter.Name} missing") { Query = One(parameter.Name, Missing(parameter.Name)!) };
                }
                foreach (var parameter in query.Where(parameter => parameter.Required))
                {
                    yield return new($"{parameter.Name} missing") { Values = One(parameter.Name, "missing") };
                }
                break;
            case 409:
                foreach (var key in keys)
                {
                    if (Rejected(key) is { } rejected)
                    {
                        yield return new($"{key} rejected") { Values = One(key, rejected) };
                    }
                }
                if (body is not null)
                {
                    var members = Members(body.BodyType);
                    if (VersionMembers.Any(members.Contains))
                    {
                        yield return new("a stale version")
                        {
                            Body = example => With(example, VersionMembers.Where(members.Contains), 999),
                        };
                    }
                    if (members.Contains("jobNamespace"))
                    {
                        yield return new("a rejected namespace") { Body = example => With(example, ["jobNamespace"], "rejected") };
                    }
                    if (members.Contains("jobs"))
                    {
                        yield return new("a batch with a rejected namespace")
                        {
                            Body = example =>
                            {
                                if (
                                    JsonNode.Parse(example ?? "{}") is JsonObject root
                                    && root["jobs"] is JsonArray { Count: > 0 } arr
                                    && arr[0] is JsonObject first
                                )
                                {
                                    first["jobNamespace"] = "rejected";
                                    return root.ToJsonString();
                                }
                                return example;
                            },
                        };
                    }
                }
                break;
            case 422:
                foreach (var key in keys.Where(key => key is "scheduleName" or "calendarName"))
                {
                    yield return new($"{key} unevaluable") { Values = One(key, "unevaluable") };
                    if (key == "calendarName")
                    {
                        yield return new($"{key} rejected") { Values = One(key, "rejected") };
                    }
                }
                break;
            case 413:
                yield return new("an oversized body") { Body = _ => $$"""{"reasonMessage":"{{new string('a', cap)}}"}""" };
                break;
            case 415:
                yield return new("a text body") { Body = _ => "x", ContentType = "text/plain" };
                break;
            case 500:
                yield return new("a failing server") { Fault = FacadeFault.Server };
                break;
            case 503:
                yield return new("an unreachable database") { Fault = FacadeFault.Database };
                yield return new("an unreachable database, for a named ledger") { Fault = FacadeFault.Database, Ledger = "elsewhere" };
                break;
        }
    }

    private static Dictionary<string, string> One(string key, string value) => new(StringComparer.Ordinal) { [key] = value };

    // A query value of no type, or a name no filter can match; a number's message is the plainest, so it goes first.
    private static int QueryRank(QueryParameterDoc parameter) =>
        parameter switch
        {
            { Kind: QueryParameterKind.Int } => 0,
            { Kind: QueryParameterKind.Long } => 1,
            { Kind: QueryParameterKind.Bool } => 2,
            { Kind: QueryParameterKind.Instant } => 3,
            { CodeKind: not null } => 4,
            _ when RefFilters.Contains(parameter.Name) => 5,
            _ => 6,
        };

    // The value of each route key the staged fakes know as absent, or as refusing the control.
    private static string? Missing(string key) =>
        key switch
        {
            "jobRef" or "parentJobRef" or "lineageRootJobRef" => FakeJobs.MissingJobRef.ToString(),
            "alertRef" => new AlertRef(Guid.Empty).ToString(),
            "workerRef" => new WorkerRef(Guid.Empty).ToString(),
            "version" => null,
            _ => "missing",
        };

    private static string? Rejected(string key) =>
        key switch
        {
            "jobRef" => FakeJobs.RejectedJobRef.ToString(),
            "alertRef" or "workerRef" or "version" => null,
            _ => "rejected",
        };

    private static HashSet<string> Members(Type body) =>
        ActaApiJsonContext.Default.GetTypeInfo(body) is { } info
            ? info.Properties.Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
            : [];

    // The example body with each member set to the value; a body that is no object, or a route without one, is left be.
    private static string? With(string? example, IEnumerable<string> members, JsonNode value)
    {
        if (JsonNode.Parse(example ?? "{}") is not JsonObject body)
        {
            return example;
        }
        foreach (var member in members)
        {
            body[member] = value.DeepClone();
        }
        return body.ToJsonString();
    }
}

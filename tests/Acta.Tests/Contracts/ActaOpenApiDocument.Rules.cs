using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Acta.Tests.Contracts;

// What the server's parsers and validators hold a request to beyond its types, as portable RE2/POSIX/ECMA-262
// JSON Schema keywords (no lookarounds, no \uXXXX regex escapes). Length caps use maxLength rather than lookaheads;
// server-enforced reservations (such as the sys. prefix) stay in member descriptions so Go (RE2) and Rust (regex)
// client generators compile every pattern without errors.
internal static partial class ActaOpenApiDocument
{
    private const string NameSegment = "[A-Za-z](?:[-0-9A-Za-z]*[0-9A-Za-z])?";
    private const string DataNameSegment = "[0-9A-Za-z](?:[-_0-9A-Za-z]*[0-9A-Za-z])?";
    private const string NameCharacter = "[-.0-9A-Za-z]";

    /// <summary>A ledger name: 1 to 16 lowercase letters, digits, or hyphens, starting with a letter and not ending with a hyphen.</summary>
    public const string LedgerNamePattern = "^[a-z](?:[a-z0-9-]{0,14}[a-z0-9])?$";

    /// <summary>A job ref as every job route reads it: job_, then 32 hex digits in either case, then an address or nothing.</summary>
    public const string JobRefPattern = "^job_[0-9A-Fa-f]{32}" + AddressPattern;

    /// <summary>An alert ref: alr_, then 32 hex digits in either case, then an address or nothing.</summary>
    public const string AlertRefPattern = "^alr_[0-9A-Fa-f]{32}" + AddressPattern;

    /// <summary>A worker ref: wrk_, then 32 hex digits in either case, then an address or nothing.</summary>
    public const string WorkerRefPattern = "^wrk_[0-9A-Fa-f]{32}" + AddressPattern;

    // A ref's optional address: @ and a ledger name as written, a lowercase letter and at most 15 lowercase letters, digits, or
    // hyphens, the last not a hyphen.
    private const string AddressPattern = "(?:@[a-z](?:[a-z0-9-]{0,14}[a-z0-9])?)?$";

    /// <summary>A 64-bit id the serializer writes as a string, as an event's ids are: decimal digits with no leading zero.</summary>
    private const string DigitsPattern = "^[1-9][0-9]*$";

    /// <summary>Display text Acta keeps as given, such as a tag value: no ASCII control character (C1 controls also refused server-side).</summary>
    public const string DisplayValuePattern = "^[^\\x00-\\x1F\\x7F]*$";

    /// <summary>Printable ASCII, the space included, as a runbook URL is.</summary>
    public const string PrintableAsciiPattern = "^[ -~]*$";

    /// <summary>
    /// A dotted-kebab name in RE2/ECMA-262 portable syntax. Length caps are emitted via <c>maxLength</c> and
    /// <c>sys.</c> reservations are enforced server-side.
    /// </summary>
    public static string NamePattern() => "^" + NameSegment + "(?:\\." + NameSegment + ")*$";

    /// <summary>
    /// A runtime data name in RE2/ECMA-262 portable syntax (<c>[a-z0-9][a-z0-9_-]*</c> segments without a trailing
    /// <c>-</c> or <c>_</c>). Length caps are emitted via <c>maxLength</c> and <c>sys.</c> reservations are server-side.
    /// </summary>
    public static string DataNamePattern() => "^" + DataNameSegment + "(?:\\." + DataNameSegment + ")*$";

    /// <summary>
    /// One rule a handler or validator holds a request member to beyond its type, written into the member's schema:
    /// <c>minimum</c>, <c>maximum</c>, <c>maxLength</c>, <c>minItems</c>, <c>maxItems</c>, and <c>pattern</c> as given.
    /// </summary>
    public sealed record MemberRule(
        string Schema,
        string Member,
        int? Minimum = null,
        int? Maximum = null,
        int? MaxLength = null,
        int? MinItems = null,
        int? MaxItems = null,
        string? Pattern = null,
        bool ReservesSystem = false
    );

    /// <summary>The request members' rules; <c>OpenApiContractTests</c> proves each against the route that holds it.</summary>
    public static readonly MemberRule[] RequestMemberRules =
    [
        new("EnqueueJobRequest", "jobNamespace", MaxLength: NameSyntax.DefaultMaxLength, Pattern: NamePattern(), ReservesSystem: true),
        new("EnqueueJobRequest", "jobName", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: NamePattern(), ReservesSystem: true),
        // A key is any text, so it carries a length and no pattern; what the server refuses beyond that is in its description.
        new("EnqueueJobRequest", "idempotencyKey", MaxLength: IdempotencyKey.MaxLength, ReservesSystem: true),
        new("EnqueueJobRequest", "correlationKey", MaxLength: NameSyntax.ExtendedMaxLength),
        new("EnqueueJobRequest", "tenantName", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: DataNamePattern(), ReservesSystem: true),
        new("EnqueueJobRequest", "delaySeconds", Minimum: 0),
        new("EnqueueJobRequest", "lane", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: DataNamePattern(), ReservesSystem: true),
        new("EnqueueJobRequest", "concurrencyKey", MaxLength: NameSyntax.ExtendedMaxLength),
        new("EnqueueJobRequest", "tags", MaxItems: TagLimits.MaxTagsPerTarget),
        new("EnqueueJobsRequest", "jobs", MinItems: 1, MaxItems: EnqueueJobsHandler.MaxRows),
        new("TagInput", "name", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: DataNamePattern(), ReservesSystem: true),
        new("TagInput", "value", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: DisplayValuePattern),
        new("UpsertTagRequest", "value", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: DisplayValuePattern),
        new(
            "RegisterTenantRequest",
            "tenantName",
            MaxLength: NameSyntax.ExtendedMaxLength,
            Pattern: DataNamePattern(),
            ReservesSystem: true
        ),
        new("RegisterTenantRequest", "displayName", MaxLength: TextLimits.TenantDisplayName),
        new("RegisterTenantRequest", "description", MaxLength: TextLimits.TenantDescription),
        new("UpdateTenantRequest", "displayName", MaxLength: TextLimits.TenantDisplayName),
        new("UpdateTenantRequest", "description", MaxLength: TextLimits.TenantDescription),
        new("UpdateNamespaceRequest", "ownerTeam", MaxLength: TextLimits.NamespaceOwnerTeam),
        new("UpdateNamespaceRequest", "description", MaxLength: TextLimits.NamespaceDescription),
        new("DefinitionPolicyOverrides", "maxAttempts", Minimum: 1, Maximum: JobDefinitionRegistration.MaxMaxAttempts),
        new(
            "DefinitionPolicyOverrides",
            "concurrencyLimit",
            Minimum: JobDefinitionRegistration.MinConcurrencyLimit,
            Maximum: JobDefinitionRegistration.MaxConcurrencyLimit
        ),
        new("DefinitionPolicyOverrides", "backoff", MaxLength: ActaTextLimits.DefinitionBackoff),
        new(
            "DefinitionPolicyOverrides",
            "executionTimeoutSeconds",
            Minimum: 1,
            Maximum: JobDefinitionRegistration.MaxExecutionTimeoutSeconds
        ),
        new("DefinitionPolicyOverrides", "deadlineSeconds", Minimum: 0),
        new("DefinitionPolicyOverrides", "retentionSeconds", Minimum: 0),
        new("DefinitionPolicyOverrides", "alertChannelName", MaxLength: TextLimits.AlertChannelName, Pattern: NamePattern()),
        new("DefinitionPolicyOverrides", "runbookUrl", MaxLength: TextLimits.RunbookUrl, Pattern: PrintableAsciiPattern),
        new("PublishCalendarRequest", "candidateVersion", Minimum: 1),
        new("UpsertScheduleRequest", "expression", MaxLength: UpsertScheduleHandler.MaxExpressionLength),
        new("UpsertScheduleRequest", "calendar", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: NamePattern(), ReservesSystem: true),
        new("UpsertScheduleRequest", "timeZoneId", MaxLength: UpsertScheduleHandler.MaxTimeZoneIdLength),
        new("UpsertScheduleRequest", "maxOutstanding", Minimum: 1),
        new("UpsertScheduleRequest", "expireAfterSeconds", Minimum: 1),
        new("UpsertScheduleRequest", "availability", MaxLength: NameSyntax.ExtendedMaxLength, Pattern: NamePattern(), ReservesSystem: true),
        new("UpsertScheduleRequest", "description", MaxLength: TextLimits.ScheduleDescription),
        new(
            "UpsertScheduleRequest",
            "tenantName",
            MaxLength: NameSyntax.ExtendedMaxLength,
            Pattern: DataNamePattern(),
            ReservesSystem: true
        ),
    ];

    /// <summary>The member, and on a removal the query parameter, that says why an operator made a call.</summary>
    public const string ReasonMember = "reasonMessage";

    /// <summary>The cap every control holds its reason to, which no host changes.</summary>
    public static readonly int ReasonMaxLength = new ActaEndpointOptions().MaxReasonMessageLength;

    /// <summary>
    /// The pattern of a path parameter: a ref's for a ref, and the portable dotted-kebab name pattern for every name.
    /// Length caps are paired via <see cref="PathMaxLength"/>.
    /// </summary>
    public static string PathPattern(string parameter) =>
        parameter switch
        {
            "jobRef" => JobRefPattern,
            "alertRef" => AlertRefPattern,
            "workerRef" => WorkerRefPattern,
            "jobNamespace" or "jobName" or "calendarName" => NamePattern(),
            "scheduleName" or "tenantName" or "tagName" or "signalName" => DataNamePattern(),
            "checkpointKind" => "^(?:variable|signal|timer|progress|child)$",
            "checkpointName" => "^[-_.0-9a-z]{1," + NameSyntax.ExtendedMaxLength.ToString(CultureInfo.InvariantCulture) + "}$",
            _ => throw new InvalidOperationException($"The path parameter {parameter} states no pattern."),
        };

    /// <summary>Maximum character length of a path parameter when the server enforces a name length cap.</summary>
    public static int? PathMaxLength(string parameter) =>
        parameter switch
        {
            "jobNamespace" => NameSyntax.DefaultMaxLength,
            "jobName" or "scheduleName" or "calendarName" or "tenantName" or "tagName" or "signalName" or "checkpointName" =>
                NameSyntax.ExtendedMaxLength,
            _ => null,
        };

    /// <summary>
    /// The portable pattern of a query parameter that filters by a name, a ref or a numeric id, null for every other.
    /// Length caps are paired via <see cref="QueryMaxLength"/>.
    /// </summary>
    public static string? QueryPattern(string parameter, string? route, bool required)
    {
        var empty = required ? "" : "^$|";
        return parameter switch
        {
            "jobNamespace" => empty + NamePattern(),
            "jobName" => empty + NamePattern(),
            "tenantName" or "lane" => "^$|" + DataNamePattern(),
            "entityId" => empty + DigitsPattern,
            "jobRef" or "parentJobRef" => empty + JobRefPattern,
            "workerRef" => empty + WorkerRefPattern,
            "nameContains" => route?.TrimEnd('/').Split('/')[^1] switch
            {
                "namespaces" => FragmentPattern(NameSyntax.DefaultMaxLength),
                "definitions" or "calendars" => FragmentPattern(NameSyntax.ExtendedMaxLength),
                _ => null,
            },
            _ => null,
        };
    }

    /// <summary>Maximum character length of a query parameter's text when the server enforces a cap.</summary>
    public static int? QueryMaxLength(string parameter, string? route) =>
        parameter switch
        {
            "jobNamespace" => NameSyntax.DefaultMaxLength,
            "jobName" or "tenantName" or "lane" => NameSyntax.ExtendedMaxLength,
            "idempotencyKey" => IdempotencyKey.MaxLength,
            "correlationKey" => NameSyntax.ExtendedMaxLength,
            "deduplicationKey" => ActaTextLimits.AlertDeduplicationKey,
            ReasonMember => ReasonMaxLength,
            "nameContains" => route?.TrimEnd('/').Split('/')[^1] switch
            {
                "namespaces" => NameSyntax.DefaultMaxLength,
                "definitions" or "calendars" => NameSyntax.ExtendedMaxLength,
                _ => null,
            },
            _ => null,
        };

    private static string FragmentPattern(int maxLength) =>
        "^" + NameCharacter + "{0," + maxLength.ToString(CultureInfo.InvariantCulture) + "}$";

    // Gives every path parameter its pattern, length cap, and an example in OpenAPI 3.1 examples-map form.
    private static void DescribePathParameter(OpenApiParameter parameter)
    {
        if (parameter.Schema is not OpenApiSchema schema)
        {
            return;
        }
        schema.Pattern = PathPattern(parameter.Name!);
        schema.MaxLength = PathMaxLength(parameter.Name!);
        parameter.Example = null;
        parameter.Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal)
        {
            ["example"] = new OpenApiExample { Value = JsonValue.Create(OpenApiExamples.RouteValues[parameter.Name!]) },
        };
    }

    // Writes each member rule into its schema, and the one cap into every request's reason.
    private static void ApplyRequestRules(IDictionary<string, IOpenApiSchema> schemas, HashSet<string> requests)
    {
        foreach (var name in requests)
        {
            if (
                schemas[name] is OpenApiSchema { Properties: { } members }
                && members.TryGetValue(ReasonMember, out var stated)
                && stated is OpenApiSchema reason
            )
            {
                reason.MaxLength = ReasonMaxLength;
            }
        }

        foreach (var rule in RequestMemberRules)
        {
            if (
                !schemas.TryGetValue(rule.Schema, out var entry)
                || entry is not OpenApiSchema { Properties: { } properties }
                || !properties.TryGetValue(rule.Member, out var member)
                || member is not OpenApiSchema schema
            )
            {
                throw new InvalidOperationException($"{rule.Schema}.{rule.Member} carries a rule but is no inline member of the document.");
            }

            schema.Minimum = rule.Minimum?.ToString(CultureInfo.InvariantCulture);
            schema.Maximum = rule.Maximum?.ToString(CultureInfo.InvariantCulture);
            schema.MaxLength = rule.MaxLength;
            schema.MinItems = rule.MinItems;
            schema.MaxItems = rule.MaxItems;
            schema.Pattern = rule.Pattern;
        }
    }
}

using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit;

namespace Acta.Tests.Contracts;

/// <summary>
/// Generates the HTTP contract from the real endpoint graph: one host over <see cref="StagedFakes"/>, every mount mapped,
/// one document per mount, its examples what that host answers. The transformers state what the serializer and the
/// handlers do that the generator cannot see, so a client generated from the document reads and sends what the server
/// writes and accepts. The document is produced here rather than at build time so the shipped <c>Acta.AspNetCore</c>
/// package carries no OpenAPI dependency.
/// </summary>
internal static partial class ActaOpenApiDocument
{
    /// <summary>The extension carrying the permission an operation needs, one of <see cref="ActaPermissions"/>.</summary>
    public const string PermissionExtension = "x-acta-permission";

    /// <summary>The version of the HTTP contract under <c>/v1</c>, not the package version.</summary>
    private const string ContractVersion = "1.0.0";

    /// <summary>The SPDX identifier of the license in the repository's LICENSE file.</summary>
    public const string LicenseIdentifier = "Apache-2.0";

    /// <summary>Where a client author reports a problem with the API: the repository's issue tracker.</summary>
    public const string ContactUrl = "https://github.com/acta-dotnet/acta/issues";

    /// <summary>Operator guide URL linked from OpenAPI <c>externalDocs</c>.</summary>
    public const string ExternalDocsUrl = "https://github.com/acta-dotnet/acta/blob/main/docs/operator-guide.md";

    /// <summary>Named schema for arbitrary JSON payload values.</summary>
    public const string JsonValueSchema = "JsonValue";

    /// <summary>Name of the optional HTTP bearer security scheme.</summary>
    public const string BearerSecurityScheme = "bearerAuth";

    /// <summary>Reusable header parameter name for <c>X-Acta-Ledger</c>.</summary>
    public const string LedgerHeaderParameter = "LedgerHeader";

    /// <summary>Reusable header parameter name for the mount's control confirmation header.</summary>
    public const string ControlConfirmationHeaderParameter = "ControlConfirmationHeader";

    /// <summary>Reusable <c>default</c> problem response component name.</summary>
    public const string DefaultErrorResponse = "DefaultError";

    // Markers the schema transformer leaves for the document transformer, which alone knows a schema's direction.
    private const string OmittedMarker = "x-acta-omitted-when-null";
    private const string RequiredMarker = "x-acta-json-required";
    private const string NotNullMarker = "x-acta-not-null";
    private const string EnumMarker = "x-acta-enum";

    /// <summary>
    /// Request members a handler refuses when absent (a 400 naming the member), which the record cannot say without
    /// claiming a non-null its serializer does not enforce. <c>OpenApiContractTests</c> proves each row.
    /// </summary>
    public static readonly Dictionary<string, string[]> HandlerRequiredMembers = new(StringComparer.Ordinal)
    {
        ["EnqueueJobRequest"] = ["jobNamespace", "jobName"],
        ["EnqueueJobsRequest"] = ["jobs"],
        ["UpdateJobInputRequest"] = ["input"],
        ["TagInput"] = ["name"],
        ["SaveCalendarDraftRequest"] = ["role", "definition"],
        ["PublishCalendarRequest"] = ["candidateVersion"],
        ["UpdateDefinitionOverridesRequest"] = ["expectedVersion", "overrides"],
        ["RetireDefinitionRequest"] = ["expectedVersion"],
        ["RegisterTenantRequest"] = ["tenantName"],
        ["UpdateNamespaceRequest"] = ["expectedVersion"],
        ["UpdateTenantRequest"] = ["expectedVersion"],
    };

    [GeneratedRegex(@"\{(?<name>[A-Za-z]+)[^}]*\}")]
    private static partial Regex RouteSegments();

    /// <summary>
    /// One Acta mount of the generating host: its pattern, whether it maps the controls, whether those require
    /// confirmation, and the confirmation header's name when it is not the default.
    /// </summary>
    public sealed record Mount(string Pattern, bool Controls, bool RequireConfirmation = true, string? ConfirmationHeaderName = null)
    {
        public string DocumentName => Pattern.Trim('/');

        /// <summary>The mount's API root, below which every path reads <c>/v1/...</c>: <c>/acta/api</c> for <c>MapActa("/acta")</c>.</summary>
        public string ApiRoot => "/" + DocumentName + "/api";
    }

    /// <summary>The contract of the default mount, <c>/acta</c> with its controls, generated once per test run.</summary>
    public static Task<string> GenerateAsync() => DefaultDocument.Value;

    private static readonly Lazy<Task<string>> DefaultDocument = new(async () =>
        (await GenerateAsync(new Mount("/acta", Controls: true)))["/acta"]
    );

    /// <summary>One document per mount, each holding its own operations, keyed by the mount's pattern.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> GenerateAsync(params Mount[] mounts)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        // The generator reads the host's options; requests and responses go through ActaApiJsonContext, whose numbers
        // are strict. The web default would document every integer as integer-or-string, which the server refuses.
        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.NumberHandling = ActaApiJsonContext.Default.Options.NumberHandling
        );
        var fakes = StagedFakes.Create();
        var faults = new FacadeFaults();
        builder.Services.AddSingleton(faults.Wrap<IJobs>(fakes.Jobs));
        // The staged provider is SQLite, whose tables live in main.
        builder.Services.AddSingleton(new SqlProviderOptions { Schema = "main" });
        // The permission mount's policies, which no caller satisfies, so each of its routes answers its 403.
        builder.Services.AddAuthorization(o =>
        {
            foreach (var permission in PermissionFilter.Permissions)
            {
                o.AddPolicy(permission, policy => policy.RequireAssertion(_ => false));
            }
        });
        // Filled once the host runs and before any document is read; the operations are the same under every mount.
        var examples = new Dictionary<string, OpenApiExamples.Example>(StringComparer.Ordinal);
        var errors = new Dictionary<(string Operation, string Status), JsonNode>();
        foreach (var mount in mounts)
        {
            builder.Services.AddOpenApi(mount.DocumentName, o => Configure(o, mount, examples, errors));
        }

        var app = builder.Build();
        // Every call to the permission mount comes from a signed-in caller, who holds no permission.
        app.Use(
            (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments(OpenApiExamples.DeniedMount, StringComparison.Ordinal))
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity("caller"));
                }
                return next(context);
            }
        );
        foreach (var mount in mounts)
        {
            // The API alone, at the URLs a dashboard mount gives it: the dashboard's pages are no part of the contract.
            var acta = app.MapActaApi(mount.Pattern + "/api", o =>
            {
                o.EnableControls = mount.Controls;
                o.Advanced.RequireControlConfirmation = mount.RequireConfirmation;
                o.Advanced.ControlConfirmationHeaderName = mount.ConfirmationHeaderName ?? o.Advanced.ControlConfirmationHeaderName;
            });
            // The handlers read their JSON body through ControlEndpointValidation rather than a bound parameter, so they
            // declare it as RequestBodyDoc metadata, translated into the framework's IAcceptsMetadata here only: in a
            // serving host the routing matcher would read it and answer the missing-body and content-type cases the
            // handlers answer themselves. Finally() so it runs after the per-endpoint conventions that write it.
            ((IEndpointConventionBuilder)acta).Finally(endpoint =>
            {
                if (endpoint.Metadata.OfType<RequestBodyDoc>().LastOrDefault() is { } doc)
                {
                    endpoint.Metadata.Add(new DeclaredRequestBody(doc));
                }
            });
        }
        // Mounts no document lists, for what the documented mounts cannot answer: the errors, provoked on routes without the
        // generator's body declaration, and a 403 from every route's permission check.
        app.MapActaApi(OpenApiExamples.ErrorsMount + "/api", o => o.EnableControls = true);
        app.MapActaApi(OpenApiExamples.DeniedMount + "/api", o =>
        {
            o.EnableControls = true;
            o.RequirePermissions = true;
        });
        app.MapOpenApi();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var _ = app;
        var apiRoot = (mounts.FirstOrDefault(m => m.Controls) ?? mounts[0]).ApiRoot;
        foreach (var (key, example) in await OpenApiExamples.CaptureAsync(app, apiRoot))
        {
            examples[key] = example;
        }
        foreach (var (key, example) in await OpenApiExamples.CaptureErrorsAsync(app, apiRoot, faults))
        {
            errors[key] = example;
        }

        var documents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var mount in mounts)
        {
            var raw = await app.GetTestClient()
                .GetStringAsync($"/openapi/{mount.DocumentName}.json", TestContext.Current.CancellationToken);
            documents[mount.Pattern] = NormalizeV31Json(raw);
        }
        return documents;
    }

    private static readonly JsonSerializerOptions WireNameOptions = new(ActaApiJsonContext.Default.Options)
    {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            ActaApiJsonContext.Default,
            ActaApiResponseJsonContext.Default
        ),
    };

    /// <summary>How the API's JSON contexts write one enum member, the only authority on it; a name they cannot write throws.</summary>
    public static string WireName(Type enumType, string memberName) =>
        JsonSerializer.Serialize(Enum.Parse(enumType, memberName), enumType, WireNameOptions).Trim('"');

    /// <summary>How the refused enqueue's problem writes its <c>reasonCode</c>, as ApiFilters spells it.</summary>
    public static string ReasonCode(EnqueueRejectionReason reason) => JsonNamingPolicy.KebabCaseLower.ConvertName(reason.ToString());

    /// <summary>
    /// An enum's members in id order, without its zero: no request may send Unspecified, and an answer carries it only for
    /// a code the host does not know, which the introduction covers.
    /// </summary>
    public static IEnumerable<string> MemberNames(Type enumType) => Enum.GetNames(enumType).Where(name => name != "Unspecified");

    /// <summary>An enum's wire values in id order: the spelling the serializer writes for each member the document states.</summary>
    public static List<JsonNode> EnumValues(Type enumType) => [.. MemberNames(enumType).Select(name => (JsonNode)WireName(enumType, name))];

    private static void Configure(
        OpenApiOptions o,
        Mount mount,
        Dictionary<string, OpenApiExamples.Example> examples,
        Dictionary<(string Operation, string Status), JsonNode> errors
    )
    {
        // A document describes one mount: the operations under its pattern, never a second mount's.
        var prefix = mount.DocumentName + "/";
        o.ShouldInclude = description => (description.RelativePath ?? "").TrimStart('/').StartsWith(prefix, StringComparison.Ordinal);

        o.AddDocumentTransformer(
            (document, _, _) =>
            {
                document.Info.Title = "Acta API";
                document.Info.Version = ContractVersion;
                document.Info.Description = DocumentDescription;
                document.Info.License = new OpenApiLicense { Name = "Apache License 2.0", Identifier = LicenseIdentifier };
                document.Info.Contact = new OpenApiContact { Name = "Acta", Url = new Uri(ContactUrl) };
                document.ExternalDocs = new OpenApiExternalDocs
                {
                    Description = "Acta operator guide covering mounts, authentication, ledgers, and HTTP controls.",
                    Url = new Uri(ExternalDocsUrl),
                };
                return Task.CompletedTask;
            }
        );
        // C# defaults on optional request members document nothing a reader needs and churn the file.
        o.AddSchemaTransformer(
            (schema, _, _) =>
            {
                schema.Default = null;
                return Task.CompletedTask;
            }
        );
        o.AddSchemaTransformer(ShapeSchema);
        var docs = new SchemaDocs();
        o.AddSchemaTransformer(
            (_, context, _) =>
            {
                docs.Record(context.JsonTypeInfo);
                return Task.CompletedTask;
            }
        );

        // A route table's handler reads its keys from the route values, unseen by the generator: each segment the
        // template names and no handler parameter binds is a required string path parameter, in template order. Every
        // path parameter, bound or not, says what its key names, with the pattern its parser takes and an example.
        o.AddOperationTransformer(
            (operation, context, _) =>
            {
                var names = RouteSegments().Matches(context.Description.RelativePath ?? "").Select(m => m.Groups["name"].Value).ToList();
                for (var i = 0; i < names.Count; i++)
                {
                    operation.Parameters ??= [];
                    if (!operation.Parameters.Any(p => p.In == ParameterLocation.Path && p.Name == names[i]))
                    {
                        operation.Parameters.Insert(
                            Math.Min(i, operation.Parameters.Count),
                            new OpenApiParameter
                            {
                                Name = names[i],
                                In = ParameterLocation.Path,
                                Required = true,
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                            }
                        );
                    }
                }
                foreach (
                    var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>().Where(p => p.In == ParameterLocation.Path)
                )
                {
                    parameter.Description ??= RouteKeys.Descriptions.GetValueOrDefault(parameter.Name!);
                    DescribePathParameter(parameter);
                }
                return Task.CompletedTask;
            }
        );
        // The handlers bind query strings through QueryReader; each endpoint declares them as QueryParameterDoc. A code
        // filter references its family's string enum schema from the model.
        o.AddOperationTransformer(
            (operation, context, _) =>
            {
                foreach (var doc in context.Description.ActionDescriptor.EndpointMetadata.OfType<QueryParameterDoc>())
                {
                    IOpenApiSchema schema = doc.Kind switch
                    {
                        _ when doc.CodeKind is { } kind => new OpenApiSchemaReference(CodeFamily(kind).Name),
                        QueryParameterKind.Int => new OpenApiSchema
                        {
                            Type = JsonSchemaType.Integer,
                            Format = "int32",
                            Minimum = doc.Minimum?.ToString(CultureInfo.InvariantCulture),
                            Default = doc.Default is { } value ? JsonValue.Create(value) : null,
                        },
                        QueryParameterKind.Long => new OpenApiSchema
                        {
                            Type = JsonSchemaType.Integer,
                            Format = "int64",
                            Minimum = doc.Minimum?.ToString(CultureInfo.InvariantCulture),
                        },
                        QueryParameterKind.Bool => new OpenApiSchema { Type = JsonSchemaType.Boolean },
                        QueryParameterKind.Instant => new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" },
                        _ => new OpenApiSchema
                        {
                            Type = JsonSchemaType.String,
                            MaxLength = QueryMaxLength(doc.Name, context.Description.RelativePath),
                            Pattern = QueryPattern(doc.Name, context.Description.RelativePath, doc.Required),
                        },
                    };
                    operation.Parameters ??= [];
                    operation.Parameters.Add(
                        new OpenApiParameter
                        {
                            Name = doc.Name,
                            In = ParameterLocation.Query,
                            Required = doc.Required,
                            Description = doc.Description,
                            Schema = doc.Repeatable ? new OpenApiSchema { Type = JsonSchemaType.Array, Items = schema } : schema,
                        }
                    );
                }
                return Task.CompletedTask;
            }
        );
        // A route declares its operation id and permission (ActaOperationAttribute); the description names the permission.
        o.AddOperationTransformer(
            (operation, context, _) =>
            {
                if (Metadata<ActaOperationAttribute>(context) is { } declared)
                {
                    operation.OperationId = declared.OperationId;
                    operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
                    operation.Extensions[PermissionExtension] = new JsonNodeExtension(JsonValue.Create(declared.Permission));
                    operation.Description = string.Join(
                        "\n\n",
                        new[] { operation.Description, $"Needs the {declared.Permission} permission." }.Where(text =>
                            !string.IsNullOrEmpty(text)
                        )
                    );
                }
                return Task.CompletedTask;
            }
        );
        // A control on a mount that requires confirmation names the mount's header, which the introduction's rule names.
        string? confirmationHeader = null;
        o.AddOperationTransformer(
            (_, context, _) =>
            {
                confirmationHeader ??= Metadata<ControlEndpointDoc>(context)?.ConfirmationHeaderName;
                return Task.CompletedTask;
            }
        );
        // A payload read streams raw stored bytes as application/octet-stream with X-Acta-Payload-Format.
        o.AddOperationTransformer(
            (operation, context, _) =>
            {
                if (
                    context
                        .Description.ActionDescriptor.EndpointMetadata.OfType<IProducesResponseTypeMetadata>()
                        .Any(produces => produces.ContentTypes.Contains(RawPayload.BinaryContentType))
                    && operation.Responses?.TryGetValue("200", out var ok) == true
                    && ok is OpenApiResponse payload
                )
                {
                    payload.Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
                    {
                        [RawPayload.BinaryContentType] = new()
                        {
                            Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.String,
                                Format = "binary",
                                Description = "The stored payload bytes in their declared format.",
                            },
                        },
                    };
                }
                return Task.CompletedTask;
            }
        );
        // A response header an endpoint sets on its successes with a body (ResponseHeaderDoc).
        o.AddOperationTransformer(
            (operation, context, _) =>
            {
                if (Metadata<ResponseHeaderDoc>(context) is { } headerDoc)
                {
                    foreach (var (code, response) in operation.Responses ?? [])
                    {
                        if (code.StartsWith('2') && response is OpenApiResponse { Content.Count: > 0 } success)
                        {
                            success.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
                            success.Headers[headerDoc.Name] = new OpenApiHeader
                            {
                                Description = headerDoc.Description,
                                Schema =
                                    headerDoc.Name == RawPayload.FormatHeader
                                        ? new OpenApiSchema
                                        {
                                            Type = JsonSchemaType.Integer,
                                            Format = "int32",
                                            Minimum = "0",
                                            Maximum = byte.MaxValue.ToString(CultureInfo.InvariantCulture),
                                        }
                                        : new OpenApiSchema { Type = JsonSchemaType.String },
                            };
                        }
                    }
                }
                return Task.CompletedTask;
            }
        );
        // One example each for the JSON request body and the JSON success, as the host over the staged fakes was sent
        // and answered them (OpenApiExamples), named for the operation.
        o.AddOperationTransformer(
            (operation, _, _) =>
            {
                if (operation.OperationId is { } id && examples.TryGetValue(id, out var example))
                {
                    Attach(operation.RequestBody?.Content, example.Request, id);
                    Attach(operation.Responses?.GetValueOrDefault(example.Status)?.Content, example.Response, id);
                }
                return Task.CompletedTask;
            }
        );
        // One example for each error an operation documents with a body, as the host answered the request that provoked
        // it (OpenApiExamples.CaptureErrorsAsync): a problem document, or a control's response where it answers with one.
        o.AddOperationTransformer(
            (operation, _, _) =>
            {
                foreach (var (status, response) in operation.Responses ?? [])
                {
                    if (
                        operation.OperationId is { } id
                        && errors.TryGetValue((id, status), out var error)
                        && response.Content is { Count: 1 } content
                    )
                    {
                        content.Single().Value.Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal)
                        {
                            [id] = new OpenApiExample { Value = error.DeepClone() },
                        };
                    }
                }
                return Task.CompletedTask;
            }
        );
        o.AddDocumentTransformer(
            (document, _, _) =>
            {
                ShapeDocument(document, mount, confirmationHeader, docs);
                return Task.CompletedTask;
            }
        );
    }

    // An enum is a string enum with the wire values the serializer writes; a ref is its string, and so is a number the
    // serializer writes as a string, an id's digits. An object leaves markers for the members its serializer omits when
    // null, the ones it refuses when absent, and the get-only ones whose getter never returns null: the generator types a
    // member nullable when its setter may take null, and with no setter at all it always does.
    private static Task ShapeSchema(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken _)
    {
        var type = Nullable.GetUnderlyingType(context.JsonTypeInfo.Type) ?? context.JsonTypeInfo.Type;
        if (type.IsEnum)
        {
            schema.Type = context.JsonTypeInfo.Type == type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
            schema.Enum = EnumValues(type);
            schema.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
            schema.Extensions[EnumMarker] = new JsonNodeExtension(JsonValue.Create(type.Name));
        }
        else if (type == typeof(JobRef) || type == typeof(AlertRef) || type == typeof(WorkerRef))
        {
            schema.Type = context.JsonTypeInfo.Type == type ? JsonSchemaType.String : JsonSchemaType.String | JsonSchemaType.Null;
        }
        else if (context.JsonPropertyInfo?.NumberHandling is { } handling && handling.HasFlag(JsonNumberHandling.WriteAsString))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = null;
            schema.Pattern = DigitsPattern;
        }
        else if (type == typeof(JsonElement))
        {
            // A member of raw JSON says what it carries from its record's docs; only a bare body says "any value".
            schema.Description = context.JsonPropertyInfo is null ? AnyJson().Description : null;
        }
        else if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Object)
        {
            var omitted = context.JsonTypeInfo.Properties.Where(Omitted).Select(p => (JsonNode)p.Name).ToArray();
            var required = context.JsonTypeInfo.Properties.Where(p => p.IsRequired).Select(p => (JsonNode)p.Name).ToArray();
            var notNull = context
                .JsonTypeInfo.Properties.Where(p => p is { Get: not null, Set: null, IsGetNullable: false })
                .Select(p => (JsonNode)p.Name)
                .ToArray();
            schema.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
            schema.Extensions[OmittedMarker] = new JsonNodeExtension(new JsonArray(omitted));
            schema.Extensions[RequiredMarker] = new JsonNodeExtension(new JsonArray(required));
            schema.Extensions[NotNullMarker] = new JsonNodeExtension(new JsonArray(notNull));
        }
        return Task.CompletedTask;
    }

    private static bool Omitted(JsonPropertyInfo property) =>
        property
            .AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), inherit: true)
            .OfType<JsonIgnoreAttribute>()
            .Any(a => a.Condition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault) == true;

    private static void ShapeDocument(OpenApiDocument document, Mount mount, string? confirmationHeader, SchemaDocs docs)
    {
        var schemas = document.Components?.Schemas ?? new Dictionary<string, IOpenApiSchema>();
        UseEnumComponents(schemas);
        UseJsonValueSchema(document, schemas);
        // A ref is one non-null string component, as a code is; a nullable member says so beside its reference.
        foreach (var name in new[] { nameof(JobRef), nameof(AlertRef), nameof(WorkerRef) })
        {
            if (schemas.TryGetValue(name, out var component) && component is OpenApiSchema reference)
            {
                reference.Type = JsonSchemaType.String;
            }
        }

        var (requests, responses) = Directions(document);
        foreach (var (name, entry) in schemas)
        {
            // Every object, members or none: an empty request still refuses unknown members.
            if (entry is not OpenApiSchema schema || schema.Type?.HasFlag(JsonSchemaType.Object) != true)
            {
                continue;
            }

            var properties = schema.Properties ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
            var omitted = Marker(schema, OmittedMarker);
            var jsonRequired = Marker(schema, RequiredMarker);
            foreach (var member in Marker(schema, NotNullMarker))
            {
                properties[member] = WithoutNull(properties[member]);
            }

            // A response requires every member the serializer always writes; a request requires only the members the runtime
            // refuses without. One schema says one required set and one nullability, so a schema serves both directions only
            // where the two required sets are the same and no handler requires a member: the request would drop that member's
            // null, which a response may write.
            var responseRequired = properties.Keys.Where(key => !omitted.Contains(key)).ToHashSet(StringComparer.Ordinal);
            var handlerRequired = HandlerRequiredMembers.GetValueOrDefault(name, []);
            var requestRequired = jsonRequired.Concat(handlerRequired).ToHashSet(StringComparer.Ordinal);
            if (
                requests.Contains(name)
                && responses.Contains(name)
                && (!requestRequired.SetEquals(responseRequired) || handlerRequired.Length > 0)
            )
            {
                throw new InvalidOperationException(
                    $"{name} is both a request and a response, and the two directions disagree on its members; give each its own record."
                );
            }

            if (responses.Contains(name))
            {
                // A member the serializer omits when null is optional and never null.
                foreach (var member in omitted)
                {
                    properties[member] = WithoutNull(properties[member]);
                }
                schema.Required = responseRequired;
            }
            if (requests.Contains(name))
            {
                // Request-only schemas forbid unknown members; schemas shared with responses stay open for forward compatibility.
                foreach (var member in handlerRequired)
                {
                    properties[member] = WithoutNull(properties[member]);
                }
                schema.Required = requestRequired;
                if (!responses.Contains(name))
                {
                    schema.AdditionalPropertiesAllowed = false;
                }
            }
        }

        foreach (var schema in schemas.Values.OfType<OpenApiSchema>())
        {
            schema.Extensions?.Remove(OmittedMarker);
            schema.Extensions?.Remove(RequiredMarker);
            schema.Extensions?.Remove(NotNullMarker);
            schema.Extensions?.Remove(EnumMarker);
        }

        // A calendar definition has its own schemas both ways: the draft takes one and the read embeds the stored one. The
        // signal body and job input stay any JSON value.
        AddCalendarDefinition(schemas);

        // What a schema can say of the payload envelope's rules without refusing a request the server takes: an empty
        // envelope is no payload, and a format id is one the envelope can carry. Which member goes with which stays in
        // the descriptions, since a client that writes every member sends nulls beside the one it means.
        if (schemas.TryGetValue(nameof(JobPayloadBody), out var envelope) && envelope is OpenApiSchema { Properties: { } payload } body)
        {
            body.MinProperties = 1;
            payload["json"] = new OpenApiSchemaReference(JsonValueSchema);
            if (payload.TryGetValue("formatId", out var formatId) && formatId is OpenApiSchema id)
            {
                id.Minimum = 1.ToString(CultureInfo.InvariantCulture);
                id.Maximum = byte.MaxValue.ToString(CultureInfo.InvariantCulture);
            }
        }

        // A discard and a schedule upsert each refuse a body that names nothing.
        foreach (var name in new[] { "DiscardOutboxRequest", "UpsertScheduleRequest" })
        {
            if (schemas.TryGetValue(name, out var entry) && entry is OpenApiSchema choice)
            {
                choice.MinProperties = 1;
            }
        }

        // An outbox verb's refs name at least one row, and the operation refuses an empty list. A requeue leaves them out for
        // every quarantined row, and a discard leaves them out when all is true. The generator writes no item schema for a
        // list of refs, so each item is pointed at the ref's component here.
        foreach (var name in new[] { "DiscardOutboxRequest", "RequeueOutboxRequest" })
        {
            if (
                schemas.TryGetValue(name, out var verb)
                && verb is OpenApiSchema { Properties: { } verbProperties }
                && verbProperties.TryGetValue("jobRefs", out var jobRefs)
                && jobRefs is OpenApiSchema refList
            )
            {
                refList.MinItems = 1;
                refList.Items = new OpenApiSchemaReference(nameof(JobRef));
            }
        }

        ApplyRequestRules(schemas, requests);
        NormalizeIntegerFormats(schemas);

        if (
            schemas.TryGetValue("ProblemDetails", out var problem)
            && problem is OpenApiSchema { Properties: { } problemProperties } problemSchema
        )
        {
            schemas["ProblemReasonCode"] = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Description =
                    "Why a call was refused, on the answers that carry it: a refused enqueue's 409 names its reason; a 400 "
                    + $"answers {RouteTable.LedgerMismatchReasonCode} for a ref or an {LedgerSender.LedgerHeader} header that "
                    + $"names a ledger the host does not answer for, and {RouteTable.LedgerRequiredReasonCode} where that "
                    + $"header is needed and missing; and a 502 answers {RouteTable.LedgerUnreachableReasonCode} when the host "
                    + "could not reach the ledger named.",
                Enum =
                [
                    .. Enum.GetValues<EnqueueRejectionReason>()
                        .Where(r => r != EnqueueRejectionReason.Unspecified)
                        .Select(r => (JsonNode)ReasonCode(r)),
                    (JsonNode)RouteTable.LedgerMismatchReasonCode,
                    (JsonNode)RouteTable.LedgerRequiredReasonCode,
                    (JsonNode)RouteTable.LedgerUnreachableReasonCode,
                ],
            };
            problemProperties["reasonCode"] = new OpenApiSchemaReference("ProblemReasonCode")
            {
                Description = "Why the call was refused, on an answer that names a reason.",
            };
            // Every problem Acta writes names its status; the other members depend on the status and the host.
            problemProperties["status"] = WithoutNull(problemProperties["status"]);
            problemSchema.Required = new HashSet<string>(["status"], StringComparer.Ordinal);
            // The problem document is ASP.NET's type, so its text is written here, not read from Acta's XML docs.
            problemSchema.Description = "Why a call failed, as an RFC 9457 problem document.";
            foreach (var (member, text) in ProblemMembers)
            {
                if (problemProperties.TryGetValue(member, out var property) && property is OpenApiSchema described)
                {
                    described.Description = text;
                }
            }
        }

        // The capabilities' provider is a string the endpoint spells from DbProvider, a code like any other.
        if (
            schemas.TryGetValue("GetCapabilitiesResponse", out var capabilities)
            && capabilities is OpenApiSchema { Properties: { } capabilityProperties }
        )
        {
            schemas[nameof(DbProvider)] = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                Enum =
                [
                    .. Enum.GetValues<DbProvider>()
                        .Where(p => p != DbProvider.Unspecified)
                        .Select(p => (JsonNode)GetCapabilitiesEndpoint.ProviderCode(p)),
                ],
            };
            capabilityProperties["provider"] = new OpenApiSchema
            {
                OneOf = [new OpenApiSchemaReference(nameof(DbProvider)), new OpenApiSchema { Type = JsonSchemaType.Null }],
            };
        }

        // Once every member has its final schema, so no later replacement drops its text.
        docs.Describe(schemas);
        DescribeEnumValues(schemas);

        // The confirmation header is an optional parameter on control operations (a JSON body or bearer token satisfies
        // the check as well), and the introduction states the rule once for the mount.
        if (confirmationHeader is not null)
        {
            document.Info.Description += "\n\n" + ConfirmationRule(confirmationHeader);
        }

        // Paths read below the mount's API root, which the one server names, so a client's base URL picks the mount.
        var paths = new OpenApiPaths();
        foreach (var (path, item) in document.Paths)
        {
            paths[path.StartsWith(mount.ApiRoot + "/", StringComparison.Ordinal) ? path[mount.ApiRoot.Length..] : path] = item;
        }
        document.Paths = paths;
        document.Servers =
        [
            new OpenApiServer
            {
                Url = mount.ApiRoot,
                Description = "The mount's API root; a host that maps Acta elsewhere serves it there.",
            },
        ];

        // Optional bearer auth scheme and reusable protocol headers, plus default problem response.
        ConfigureSecurityAndProtocolHeaders(document, confirmationHeader);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, item) in document.Paths)
        {
            foreach (var (method, operation) in item.Operations ?? [])
            {
                // In status order, whichever of the group's or the route's declarations made each one, each saying what its
                // status means for the route.
                var byStatus = new OpenApiResponses();
                foreach (var (code, response) in (operation.Responses ?? []).OrderBy(r => r.Key, StringComparer.Ordinal))
                {
                    if (
                        response is OpenApiResponse declared
                        && (
                            RouteResponses.GetValueOrDefault((operation.OperationId ?? "", code))
                            ?? ResponseDescription(code, method == HttpMethod.Get, declared, schemas)
                        )
                            is { } text
                    )
                    {
                        declared.Description = text;
                    }
                    byStatus[code] = response;
                }
                byStatus["default"] = new OpenApiResponseReference(DefaultErrorResponse);
                operation.Responses = byStatus;

                operation.Parameters ??= [];
                if (!string.Equals(operation.OperationId, "listLedgers", StringComparison.Ordinal))
                {
                    operation.Parameters.Add(new OpenApiParameterReference(LedgerHeaderParameter));
                }
                if (confirmationHeader is not null && method != HttpMethod.Get)
                {
                    operation.Parameters.Add(new OpenApiParameterReference(ControlConfirmationHeaderParameter));
                }

                if (string.IsNullOrEmpty(operation.OperationId) || !ids.Add(operation.OperationId))
                {
                    throw new InvalidOperationException(
                        $"{method} {path}: operation id '{operation.OperationId}' is empty or already taken."
                    );
                }
            }
        }

        foreach (var tag in document.Tags ?? new HashSet<OpenApiTag>())
        {
            tag.Description ??= TagDescriptions.GetValueOrDefault(tag.Name!);
        }

        DeduplicateComponents(document);
    }

    private static readonly Dictionary<string, string> ProblemMembers = new(StringComparer.Ordinal)
    {
        ["type"] = "A URI that identifies the kind of problem.",
        ["title"] = "A short summary of the kind of problem.",
        ["status"] = "The HTTP status code of this answer.",
        ["detail"] = "What went wrong in this call; it names the parameter or member at fault when there is one.",
        ["instance"] = "A URI for this occurrence of the problem, when the server sets one.",
    };

    // One schema per enum, a non-null string under the enum's name, and every use a reference to it: nullable where the
    // member is. The generator inlines some nullable members and makes a component nullable when its first use was.
    private static void UseEnumComponents(IDictionary<string, IOpenApiSchema> schemas)
    {
        foreach (var component in schemas.Values.OfType<OpenApiSchema>().Where(schema => EnumName(schema) is not null))
        {
            component.Type = JsonSchemaType.String;
        }

        foreach (var schema in schemas.Values.OfType<OpenApiSchema>().ToList())
        {
            foreach (var (member, property) in schema.Properties?.ToList() ?? [])
            {
                if (property is OpenApiSchema inline && EnumName(inline) is { } name)
                {
                    if (!schemas.ContainsKey(name))
                    {
                        schemas[name] = new OpenApiSchema
                        {
                            Type = JsonSchemaType.String,
                            Enum = inline.Enum is { } values ? [.. values.Select(v => v.DeepClone())] : null,
                        };
                    }
                    IOpenApiSchema reference = new OpenApiSchemaReference(name);
                    schema.Properties![member] =
                        inline.Type?.HasFlag(JsonSchemaType.Null) == true
                            ? new OpenApiSchema
                            {
                                OneOf = [reference, new OpenApiSchema { Type = JsonSchemaType.Null }],
                                Description = inline.Description,
                            }
                            : reference;
                }
            }
        }
    }

    // Raw JSON is any JSON value, referenced through one named JsonValue component so code generators
    // emit a clean alias instead of anonymous inline response/request classes.
    private static void UseJsonValueSchema(OpenApiDocument document, IDictionary<string, IOpenApiSchema> schemas)
    {
        schemas.Remove(nameof(JsonElement));
        schemas[JsonValueSchema] = new OpenApiSchema
        {
            Description = "Any JSON value: an object, array, string, number, boolean, or null.",
        };

        static bool IsAnyJson(IOpenApiSchema? schema) => schema is OpenApiSchemaReference { Reference.Id: nameof(JsonElement) };
        foreach (
            var media in document
                .Paths.Values.SelectMany(item => item.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>())
                .SelectMany(operation => operation.RequestBody?.Content?.Values ?? Enumerable.Empty<OpenApiMediaType>())
                .Where(media => IsAnyJson(media.Schema))
        )
        {
            media.Schema = new OpenApiSchemaReference(JsonValueSchema);
        }
        foreach (var schema in schemas.Values.OfType<OpenApiSchema>())
        {
            foreach (var (member, _) in schema.Properties?.Where(property => IsAnyJson(property.Value)).ToList() ?? [])
            {
                schema.Properties![member] = new OpenApiSchemaReference(JsonValueSchema);
            }
        }
    }

    // Standard OpenAPI integer formats are int32 and int64; normalize byte's non-standard uint8 format.
    private static void NormalizeIntegerFormats(IDictionary<string, IOpenApiSchema> schemas)
    {
        foreach (var schema in schemas.Values)
        {
            Walk(schema);
        }

        static void Walk(IOpenApiSchema? entry)
        {
            if (entry is not OpenApiSchema schema)
            {
                return;
            }
            if (string.Equals(schema.Format, "uint8", StringComparison.Ordinal))
            {
                schema.Format = "int32";
                schema.Minimum ??= "0";
                schema.Maximum ??= byte.MaxValue.ToString(CultureInfo.InvariantCulture);
            }
            foreach (var prop in schema.Properties?.Values ?? [])
            {
                Walk(prop);
            }
            Walk(schema.Items);
            Walk(schema.AdditionalProperties);
            foreach (var branch in (schema.OneOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.AllOf ?? []))
            {
                Walk(branch);
            }
        }
    }

    private static void ConfigureSecurityAndProtocolHeaders(OpenApiDocument document, string? confirmationHeader)
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
        document.Components.SecuritySchemes[BearerSecurityScheme] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Optional bearer credential; the host configures authentication and permission checks.",
        };
        document.Security =
        [
            new OpenApiSecurityRequirement(),
            new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerSecurityScheme, document)] = [] },
        ];

        document.Components.Parameters ??= new Dictionary<string, IOpenApiParameter>(StringComparer.Ordinal);
        document.Components.Parameters[LedgerHeaderParameter] = new OpenApiParameter
        {
            Name = LedgerSender.LedgerHeader,
            In = ParameterLocation.Header,
            Required = false,
            Description = "Target ledger name on a named-ledger host or hub; omit on an unnamed host.",
            Schema = new OpenApiSchema
            {
                Type = JsonSchemaType.String,
                MaxLength = NameSyntax.MaxLedgerNameLength,
                Pattern = LedgerNamePattern,
            },
        };
        if (confirmationHeader is not null)
        {
            document.Components.Parameters[ControlConfirmationHeaderParameter] = new OpenApiParameter
            {
                Name = confirmationHeader,
                In = ParameterLocation.Header,
                Required = false,
                Description =
                    "Set to true on control calls sent without a JSON body or bearer token to prove the call is not a cross-site form post.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Pattern = "^true$" },
            };
        }

        document.Components.Responses ??= new Dictionary<string, IOpenApiResponse>(StringComparer.Ordinal);
        document.Components.Responses[DefaultErrorResponse] = new OpenApiResponse
        {
            Description =
                "An unexpected error response, such as a gateway error or rate limit; the problem document describes the failure.",
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/problem+json"] = new()
                {
                    Schema = new OpenApiSchemaReference("ProblemDetails"),
                    Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal)
                    {
                        ["ledgerUnreachable"] = new OpenApiExample
                        {
                            Value = new JsonObject
                            {
                                ["type"] = "https://tools.ietf.org/html/rfc9110#section-15.6.3",
                                ["title"] = "Ledger unreachable.",
                                ["status"] = 502,
                                ["detail"] = "Ledger 'us' did not answer.",
                                ["reasonCode"] = RouteTable.LedgerUnreachableReasonCode,
                            },
                        },
                    },
                },
            },
        };
    }

    private static OpenApiSchema AnyJson() => new() { Description = "Any JSON value, kept as sent." };

    private static void Attach(IDictionary<string, OpenApiMediaType>? content, JsonNode? value, string name)
    {
        if (value is not null && content?.TryGetValue("application/json", out var media) == true)
        {
            media.Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal)
            {
                [name] = new OpenApiExample { Value = value },
            };
        }
    }

    // A code reads as well as it parses: its description lists every enum value with what each means where its
    // family's [Code] says so, and its example is the first value.
    private static void DescribeEnumValues(IDictionary<string, IOpenApiSchema> schemas)
    {
        foreach (var (name, entry) in schemas)
        {
            if (entry is not OpenApiSchema { Enum: { Count: > 0 } enumValues } schema)
            {
                continue;
            }

            var values = enumValues.Select(value => value!.GetValue<string>()).ToList();
            var family = typeof(IJobs)
                .Assembly.GetTypes()
                .Concat(typeof(ActaApiJsonContext).Assembly.GetTypes())
                .FirstOrDefault(type => type.IsEnum && type.Name == name);
            var meanings = family is null
                ? []
                : MemberNames(family).Select(member => family.GetField(member)!.GetCustomAttribute<CodeAttribute>()?.Description).ToList();
            var list =
                meanings.Count == values.Count && meanings.All(meaning => meaning is not null)
                    ? "Values:\n" + string.Join("\n", values.Select((value, i) => $"- {value}: {meanings[i]}"))
                    : $"Values: {string.Join(", ", values)}.";
            schema.Description = string.Join("\n\n", new[] { schema.Description, list }.Where(text => !string.IsNullOrEmpty(text)));
            // OpenAPI 3.1 takes a schema's examples as JSON Schema's array; the 3.0 companion downgrades to singular example.
            schema.Examples = [JsonValue.Create(values[0])];
        }
    }

    private static string? EnumName(OpenApiSchema schema) =>
        schema.Extensions?.TryGetValue(EnumMarker, out var value) == true && value is JsonNodeExtension { Node: JsonValue name }
            ? name.GetValue<string>()
            : null;

    // The component schemas reachable from request bodies and from responses, following references.
    private static (HashSet<string> Requests, HashSet<string> Responses) Directions(OpenApiDocument document)
    {
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var responses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in document.Paths.Values.SelectMany(item => item.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>()))
        {
            foreach (var media in operation.RequestBody?.Content?.Values ?? Enumerable.Empty<OpenApiMediaType>())
            {
                Reach(media.Schema, document, requests);
            }
            foreach (
                var media in (operation.Responses?.Values ?? Enumerable.Empty<IOpenApiResponse>()).SelectMany(response =>
                    response.Content?.Values ?? Enumerable.Empty<OpenApiMediaType>()
                )
            )
            {
                Reach(media.Schema, document, responses);
            }
        }
        return (requests, responses);
    }

    private static void Reach(IOpenApiSchema? schema, OpenApiDocument document, HashSet<string> reached)
    {
        switch (schema)
        {
            case null:
                return;
            case OpenApiSchemaReference reference when reference.Reference.Id is { } id:
                if (reached.Add(id) && document.Components?.Schemas?.TryGetValue(id, out var target) == true)
                {
                    Reach(target, document, reached);
                }
                return;
        }

        foreach (
            var child in (schema.Properties?.Values ?? []).Concat(schema.OneOf ?? []).Concat(schema.AnyOf ?? []).Concat(schema.AllOf ?? [])
        )
        {
            Reach(child, document, reached);
        }
        Reach(schema.Items, document, reached);
        Reach(schema.AdditionalProperties, document, reached);
    }

    private static HashSet<string> Marker(OpenApiSchema schema, string marker) =>
        schema.Extensions?.TryGetValue(marker, out var value) == true && value is JsonNodeExtension { Node: JsonArray names }
            ? names.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
            : [];

    // The member without its null: a type array loses null, and a nullable reference becomes the reference itself.
    private static IOpenApiSchema WithoutNull(IOpenApiSchema member) =>
        member switch
        {
            OpenApiSchema { OneOf: { Count: 2 } branches } when branches.Any(b => b is OpenApiSchema { Type: JsonSchemaType.Null }) =>
                branches.First(b => b is not OpenApiSchema { Type: JsonSchemaType.Null }),
            OpenApiSchema { Type: { } type } inline when type.HasFlag(JsonSchemaType.Null) => Without(inline, type & ~JsonSchemaType.Null),
            _ => member,
        };

    private static OpenApiSchema Without(OpenApiSchema schema, JsonSchemaType type)
    {
        schema.Type = type;
        return schema;
    }

    private static Type CodeFamily(string codeKind) =>
        typeof(IJobs).Assembly.GetTypes().Single(t => t.IsEnum && t.GetCustomAttribute<CodeKindAttribute>()?.CodeKind == codeKind);

    private static T? Metadata<T>(OpenApiOperationTransformerContext context)
        where T : class => context.Description.ActionDescriptor.EndpointMetadata.OfType<T>().LastOrDefault();

    private const string DocumentDescription =
        "Acta's operator API, the one the dashboard uses. Lists page by cursor: pass a page's nextCursor back as cursor "
        + "until hasMore is false; a cursor is tied to its query. Every POST, PUT, and DELETE is a control, and answers 403 "
        + "where the host has not enabled controls. A control whose request object is optional acts with its defaults when the "
        + "request has no body, with or without a JSON content type. A signal raise takes any JSON value instead, and no "
        + "bytes raise a presence-only signal. POST /jobs answers 201 when it inserted the job and 200 when an idempotency key matched an "
        + "existing one, with the job's URL in Location either way. Payload downloads stream raw bytes as "
        + "application/octet-stream with X-Acta-Payload-Format naming the format id (1 for UTF-8 JSON). "
        + "Code schemas declare standard enum values; a newer Acta can answer one a client does not know, which it treats as "
        + "unknown. The document declares optional HTTP bearer "
        + "authentication (bearerAuth); the host configures its own authentication, which a client sends as the host asks. "
        + "Each operation names the permission it needs in x-acta-permission; where the host turns permission checks on, a call "
        + "with no credential answers 401, and one whose caller lacks the permission answers 403."
        + "\n\n"
        + LedgerRule;

    // The introduction's paragraph on the optional X-Acta-Ledger header, declared on every operation except GET /ledgers.
    private const string LedgerRule =
        $"A host whose ledger has a name answers a request only when its {LedgerSender.LedgerHeader} header names a ledger: the "
        + "host's own, or one the host reaches by that ledger's API, which it sends the request on to and answers from, with "
        + $"{LedgerSender.LedgerHeader} on the answer naming the ledger it came from. Every operation except GET /ledgers accepts "
        + $"{LedgerSender.LedgerHeader}; GET /capabilities without one answers for the host's own ledger. Without the header "
        + $"such a host answers 400 with the reasonCode {RouteTable.LedgerRequiredReasonCode}; for a name it does not answer "
        + $"for, 400 with {RouteTable.LedgerMismatchReasonCode}; and when it cannot reach the ledger, 502 with "
        + $"{RouteTable.LedgerUnreachableReasonCode}, which no operation lists. A host whose ledger has no name takes no "
        + "header, and refuses one. A hub, a host with no ledger of its own, requires the header as a named ledger does, and "
        + "its capabilities name no provider, schema or ledger.";

    // The introduction's paragraph for a mount whose controls require confirmation, naming its header.
    private static string ConfirmationRule(string header) =>
        $"A call that changes something must show that it is no cross-site form post, in one of three ways: the header {header}: true, "
        + "a JSON content type, or a Bearer authorization header. A client that sends a JSON body or a bearer token passes without "
        + "doing anything more; for a call with no body and no bearer token, send the header.";

    /// <summary>The framework-shaped body declaration the generator reads, built from a RequestBodyDoc.</summary>
    private sealed class DeclaredRequestBody(RequestBodyDoc doc) : IAcceptsMetadata
    {
        public IReadOnlyList<string> ContentTypes { get; } = ["application/json"];

        public Type? RequestType { get; } = doc.BodyType;

        public bool IsOptional { get; } = doc.Optional;
    }
}

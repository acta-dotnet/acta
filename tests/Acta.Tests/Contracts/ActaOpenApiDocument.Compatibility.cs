using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Acta.Tests.Contracts;

internal static partial class ActaOpenApiDocument
{
    private const string Apache2LicenseUrl = "https://www.apache.org/licenses/LICENSE-2.0";

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Lazy<Task<string>> DefaultDocumentV30 = new(async () => ConvertToOpenApi30(await GenerateAsync()));

    /// <summary>The OpenAPI 3.0.x companion contract of the default mount for 3.0-only generators (NSwag, oapi-codegen, progenitor).</summary>
    public static Task<string> GenerateV30Async() => DefaultDocumentV30.Value;

    /// <summary>
    /// Normalizes the serialized OpenAPI 3.1 document for broad generator compatibility:
    /// places the concrete type before <c>"null"</c> in nullable type arrays (<c>["string", "null"]</c>)
    /// and makes <c>ProblemDetails.additionalProperties: true</c> explicit.
    /// </summary>
    internal static string NormalizeV31Json(string json)
    {
        var root = JsonNode.Parse(json)!;
        ReorderNullLast(root);
        EnsureProblemDetailsAdditionalProperties(root);
        return root.ToJsonString(IndentedJson);
    }

    /// <summary>
    /// Converts the OpenAPI 3.1 contract into a strictly compliant OpenAPI 3.0.4 document using
    /// <see cref="OpenApiDocument.SerializeAsV3"/> plus structural 3.0 normalization so 3.0-only
    /// generators see zero 3.1 constructs (no type arrays, no <c>$ref</c> siblings, no <c>license.identifier</c>,
    /// no schema-level <c>examples</c> arrays, and <c>nullable: true</c> + <c>allOf</c> for nullable references).
    /// </summary>
    internal static string ConvertToOpenApi30(string v31Json)
    {
        var parsed = OpenApiDocument.Parse(v31Json);
        if (parsed.Document is null || (parsed.Diagnostic?.Errors.Count ?? 0) > 0)
        {
            var errors = string.Join("; ", parsed.Diagnostic?.Errors.Select(e => e.Message) ?? []);
            throw new InvalidOperationException($"Failed to parse OpenAPI 3.1 document for 3.0 export: {errors}");
        }

        var v31Root = JsonNode.Parse(v31Json)!;
        using var sw = new StringWriter(CultureInfo.InvariantCulture);
        parsed.Document.SerializeAsV3(new OpenApiJsonWriter(sw));
        var root = JsonNode.Parse(sw.ToString())!;
        var v30Schemas = root["components"]?["schemas"] as JsonObject;
        NormalizeV30Node(root, v30Schemas, insideSchemas: false);
        RestoreV30RefDescriptions(v31Root["components"]?["schemas"], root["components"]?["schemas"]);
        if (root["info"]?["license"] is JsonObject license)
        {
            license.Remove("identifier");
            license["url"] ??= Apache2LicenseUrl;
        }
        EnsureProblemDetailsAdditionalProperties(root);
        return root.ToJsonString(IndentedJson);
    }

    private static void ReorderNullLast(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["type"] is JsonArray { Count: > 1 } types && types[0]?.GetValue<string>() == "null")
                {
                    var reordered = new JsonArray();
                    foreach (var item in types)
                    {
                        if (item?.GetValue<string>() != "null")
                        {
                            reordered.Add(item?.DeepClone());
                        }
                    }
                    reordered.Add("null");
                    obj["type"] = reordered;
                }
                foreach (var unionKey in new[] { "oneOf", "anyOf" })
                {
                    if (obj[unionKey] is JsonArray { Count: > 1 } branches && IsNullTypeBranch(branches[0]))
                    {
                        var reordered = new JsonArray();
                        var nullBranches = new List<JsonNode>();
                        foreach (var branch in branches.OfType<JsonNode>())
                        {
                            if (IsNullTypeBranch(branch))
                            {
                                nullBranches.Add(branch.DeepClone());
                            }
                            else
                            {
                                reordered.Add(branch.DeepClone());
                            }
                        }
                        foreach (var nullBranch in nullBranches)
                        {
                            reordered.Add(nullBranch);
                        }
                        obj[unionKey] = reordered;
                    }
                }
                foreach (var (_, value) in obj)
                {
                    ReorderNullLast(value);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    ReorderNullLast(item);
                }
                break;
        }
    }

    private static void EnsureProblemDetailsAdditionalProperties(JsonNode root)
    {
        if (root["components"]?["schemas"]?["ProblemDetails"] is JsonObject problem)
        {
            problem["additionalProperties"] = true;
        }
    }

    private static void NormalizeV30Node(JsonNode? node, JsonObject? schemas, bool insideSchemas)
    {
        switch (node)
        {
            case JsonObject obj:
                // OpenAPI 3.0 forbids sibling keywords beside $ref; preserve schema descriptions via allOf.
                if (obj.ContainsKey("$ref") && obj.Count > 1)
                {
                    var reference = obj["$ref"]!.DeepClone();
                    var description = insideSchemas ? obj["description"]?.DeepClone() : null;
                    obj.Clear();
                    if (description is not null)
                    {
                        obj["allOf"] = new JsonArray(new JsonObject { ["$ref"] = reference });
                        obj["description"] = description;
                    }
                    else
                    {
                        obj["$ref"] = reference;
                    }
                    return;
                }

                // Convert nullable type arrays [T, "null"] -> type: T, nullable: true.
                if (obj["type"] is JsonArray types)
                {
                    var nonNull = types.Where(t => t?.GetValue<string>() != "null").ToList();
                    var hasNull = types.Count != nonNull.Count;
                    if (nonNull.Count == 1)
                    {
                        obj["type"] = nonNull[0]!.DeepClone();
                        if (hasNull)
                        {
                            obj["nullable"] = true;
                        }
                    }
                }

                // Convert oneOf: [{ $ref }, { type: "null" | nullable: true }] -> type: <target type>, nullable: true, allOf: [{ $ref }].
                // OAS 3.0.3/3.0.4 requires `type` in the same Schema Object for `nullable: true` to take effect under strict validators.
                if (obj["oneOf"] is JsonArray { Count: 2 } oneOf && TryExtractNullableRef(oneOf, out var refTarget))
                {
                    obj.Remove("oneOf");
                    if (ResolveReferencedSchemaType(schemas, refTarget) is { } targetType)
                    {
                        obj["type"] = targetType;
                    }
                    obj["nullable"] = true;
                    obj["allOf"] = new JsonArray(new JsonObject { ["$ref"] = refTarget });
                }

                // Schema-level JSON Schema 2020-12 `examples` array -> OpenAPI 3.0 singular `example`.
                if (obj["examples"] is JsonArray { Count: > 0 } schemaExamples)
                {
                    var first = schemaExamples[0]?.DeepClone();
                    obj.Remove("examples");
                    if (first is not null && !obj.ContainsKey("example"))
                    {
                        obj["example"] = first;
                    }
                }

                foreach (var (key, value) in obj.ToList())
                {
                    NormalizeV30Node(value, schemas, insideSchemas || key == "schemas" || key == "schema");
                }
                break;

            case JsonArray array:
                foreach (var item in array)
                {
                    NormalizeV30Node(item, schemas, insideSchemas);
                }
                break;
        }
    }

    private static string? ResolveReferencedSchemaType(JsonObject? schemas, string refTarget)
    {
        const string Prefix = "#/components/schemas/";
        if (schemas is null || !refTarget.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var name = refTarget[Prefix.Length..];
        if (schemas[name] is not JsonObject target)
        {
            return null;
        }

        return target["type"] switch
        {
            JsonValue single when single.TryGetValue<string>(out var value) => value,
            JsonArray arr => arr.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var s) ? s : null)
                .FirstOrDefault(s => s is not null and not "null"),
            _ => null,
        };
    }

    private static void RestoreV30RefDescriptions(JsonNode? v31Node, JsonNode? v30Node)
    {
        if (v31Node is JsonObject v31Obj && v30Node is JsonObject v30Obj)
        {
            if (
                v31Obj.ContainsKey("$ref")
                && v31Obj["description"] is { } description
                && v30Obj.Count == 1
                && v30Obj["$ref"] is { } reference
            )
            {
                var target = reference.DeepClone();
                v30Obj.Clear();
                v30Obj["allOf"] = new JsonArray(new JsonObject { ["$ref"] = target });
                v30Obj["description"] = description.DeepClone();
                return;
            }

            foreach (var (key, v31Value) in v31Obj)
            {
                if (v30Obj.TryGetPropertyValue(key, out var v30Value))
                {
                    RestoreV30RefDescriptions(v31Value, v30Value);
                }
            }
        }
        else if (v31Node is JsonArray v31Arr && v30Node is JsonArray v30Arr && v31Arr.Count == v30Arr.Count)
        {
            for (var i = 0; i < v31Arr.Count; i++)
            {
                RestoreV30RefDescriptions(v31Arr[i], v30Arr[i]);
            }
        }
    }

    private static bool IsNullTypeBranch(JsonNode? node) =>
        node is JsonObject obj && obj.Count == 1 && obj["type"]?.GetValue<string>() == "null";

    private static bool TryExtractNullableRef(JsonArray branches, out string refTarget)
    {
        refTarget = "";
        string? foundRef = null;
        var foundNull = false;
        foreach (var branch in branches)
        {
            if (branch is not JsonObject obj)
            {
                return false;
            }
            if (obj["$ref"]?.GetValue<string>() is { } target)
            {
                foundRef = target;
            }
            else if (
                obj["type"]?.GetValue<string>() == "null"
                || (
                    obj["nullable"]?.GetValue<bool>() == true
                    && !obj.ContainsKey("$ref")
                    && !obj.ContainsKey("type")
                    && (obj["enum"] is not JsonArray values || (values.Count == 1 && values[0] is null))
                )
            )
            {
                foundNull = true;
            }
        }
        if (foundRef is not null && foundNull)
        {
            refTarget = foundRef;
            return true;
        }
        return false;
    }
}

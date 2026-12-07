using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace Acta.Tests.Contracts;

internal static partial class ActaOpenApiDocument
{
    /// <summary>
    /// Extracts parameters and error responses that appear on two or more operations into
    /// <c>components.parameters</c> and <c>components.responses</c>, replacing each inline copy with a <c>$ref</c>.
    /// Error responses are grouped by structural contract (status, description, schema, and permission bucket for 403),
    /// merging distinct captured examples onto the shared component so numbered clones like <c>BadRequest2..13</c>
    /// and <c>NotFound2..5</c> never appear.
    /// </summary>
    private static void DeduplicateComponents(OpenApiDocument document)
    {
        document.Components ??= new OpenApiComponents();
        DeduplicateParameters(document);
        DeduplicateResponses(document);
    }

    private static void DeduplicateParameters(OpenApiDocument document)
    {
        var occurrences = new Dictionary<string, List<(OpenApiOperation Operation, int Index, OpenApiParameter Parameter)>>(
            StringComparer.Ordinal
        );
        foreach (var item in document.Paths.Values)
        {
            foreach (var operation in item.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>())
            {
                if (operation.Parameters is not { Count: > 0 } parameters)
                {
                    continue;
                }

                for (var i = 0; i < parameters.Count; i++)
                {
                    if (parameters[i] is not OpenApiParameter parameter)
                    {
                        continue;
                    }

                    var key = SerializeParameter(parameter);
                    if (!occurrences.TryGetValue(key, out var list))
                    {
                        list = [];
                        occurrences[key] = list;
                    }
                    list.Add((operation, i, parameter));
                }
            }
        }

        var duplicated = occurrences
            .Values.Where(list => list.Count >= 2)
            .OrderBy(list => list[0].Parameter.Name, StringComparer.Ordinal)
            .ThenBy(list => list[0].Parameter.In?.ToString(), StringComparer.Ordinal)
            .ThenByDescending(list => list.Count)
            .ThenBy(list => list[0].Parameter.Description, StringComparer.Ordinal)
            .ToList();

        var components = new SortedDictionary<string, IOpenApiParameter>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (existingName, existingParam) in document.Components!.Parameters ?? new Dictionary<string, IOpenApiParameter>())
        {
            components[existingName] = existingParam;
            usedNames.Add(existingName);
        }

        foreach (var group in duplicated)
        {
            var sample = group[0].Parameter;
            var baseName = Pascal(sample.Name ?? "Parameter");
            var locationSuffix = sample.In == ParameterLocation.Path ? "Path" : "Query";
            var name = usedNames.Contains(baseName)
                ? usedNames.Contains(baseName + locationSuffix)
                    ? NextAvailable(baseName + locationSuffix, usedNames)
                    : baseName + locationSuffix
                : baseName;
            usedNames.Add(name);
            components[name] = sample;

            foreach (var (operation, index, _) in group)
            {
                operation.Parameters![index] = new OpenApiParameterReference(name);
            }
        }

        if (components.Count > 0)
        {
            document.Components!.Parameters = new Dictionary<string, IOpenApiParameter>(components, StringComparer.Ordinal);
        }
    }

    private static void DeduplicateResponses(OpenApiDocument document)
    {
        var occurrences = new Dictionary<string, List<(OpenApiOperation Operation, string Status, OpenApiResponse Response)>>(
            StringComparer.Ordinal
        );
        foreach (var item in document.Paths.Values)
        {
            foreach (var operation in item.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>())
            {
                if (operation.Responses is not { Count: > 0 } responses)
                {
                    continue;
                }

                foreach (var (status, entry) in responses)
                {
                    if (status[0] is not ('4' or '5') || entry is not OpenApiResponse response)
                    {
                        continue;
                    }

                    var key = ResponseStructureSignature(status, response, operation);
                    if (!occurrences.TryGetValue(key, out var list))
                    {
                        list = [];
                        occurrences[key] = list;
                    }
                    list.Add((operation, status, response));
                }
            }
        }

        var duplicated = occurrences
            .Values.Where(list => list.Count >= 2)
            .OrderBy(list => list[0].Status, StringComparer.Ordinal)
            .ThenByDescending(list => list.Count)
            .ThenBy(list => list[0].Response.Description, StringComparer.Ordinal)
            .ThenBy(list => ResponseExampleJson(list[0].Response), StringComparer.Ordinal)
            .ToList();

        var components = new SortedDictionary<string, IOpenApiResponse>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (existingName, existingResponse) in document.Components!.Responses ?? new Dictionary<string, IOpenApiResponse>())
        {
            components[existingName] = existingResponse;
            usedNames.Add(existingName);
        }

        foreach (var group in duplicated)
        {
            var status = group[0].Status;
            var merged = MergeResponseGroup(group);
            var baseName = ResponseComponentBaseName(status, merged, group[0].Operation);
            var name = usedNames.Contains(baseName) ? NextAvailable(baseName, usedNames) : baseName;
            usedNames.Add(name);
            components[name] = merged;

            foreach (var (operation, code, _) in group)
            {
                operation.Responses![code] = new OpenApiResponseReference(name);
            }
        }

        if (components.Count > 0)
        {
            document.Components!.Responses = new Dictionary<string, IOpenApiResponse>(components, StringComparer.Ordinal);
        }
    }

    private static string SerializeParameter(OpenApiParameter parameter)
    {
        using var sw = new StringWriter(CultureInfo.InvariantCulture);
        parameter.SerializeAsV31(new OpenApiJsonWriter(sw));
        return sw.ToString();
    }

    // Group responses by status, description, headers, and media-type schemas (ignoring per-operation example values),
    // except 403 keeps permission buckets separate so each shared 403 example names the exact permission its routes need,
    // and 415 separates required-body vs optional-body wording when their examples document distinct rules.
    private static string ResponseStructureSignature(string status, OpenApiResponse response, OpenApiOperation operation)
    {
        var skeleton = CloneWithoutExamples(response);
        using var sw = new StringWriter(CultureInfo.InvariantCulture);
        skeleton.SerializeAsV31(new OpenApiJsonWriter(sw));
        var bucket = status switch
        {
            "403" => OperationPermission(operation),
            "415" => ResponseExampleJson(response).Contains("with a body", StringComparison.Ordinal) ? "optional-body" : "required-body",
            _ => "",
        };
        return status + "\n" + bucket + "\n" + sw;
    }

    private static string OperationPermission(OpenApiOperation operation) =>
        operation.Extensions?.TryGetValue(PermissionExtension, out var ext) == true
        && ext is JsonNodeExtension { Node: JsonValue val }
        && val.TryGetValue<string>(out var perm)
            ? perm
            : "";

    private static string ResponseExampleJson(OpenApiResponse response)
    {
        if (response.Content is { Count: 1 } content && content.Single().Value.Examples is { Count: >= 1 } examples)
        {
            return examples.First().Value.Value?.ToJsonString() ?? "";
        }
        return "";
    }

    private static OpenApiResponse CloneWithoutExamples(OpenApiResponse source)
    {
        var clone = new OpenApiResponse
        {
            Description = source.Description,
            Headers = source.Headers is { Count: > 0 } headers
                ? new Dictionary<string, IOpenApiHeader>(headers, StringComparer.Ordinal)
                : null,
        };
        if (source.Content is { Count: > 0 } content)
        {
            clone.Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal);
            foreach (var (mediaType, media) in content)
            {
                clone.Content[mediaType] = new OpenApiMediaType { Schema = media.Schema };
            }
        }
        return clone;
    }

    private static OpenApiResponse MergeResponseGroup(List<(OpenApiOperation Operation, string Status, OpenApiResponse Response)> group)
    {
        var merged = CloneWithoutExamples(group[0].Response);
        if (merged.Content is not { Count: > 0 } mergedContent)
        {
            return merged;
        }

        foreach (var (mediaType, media) in mergedContent)
        {
            // Deduplicate captured examples by JSON value while keeping deterministic operation-id names when multiple exist.
            var distinct = new Dictionary<string, (string Key, JsonNode Value)>(StringComparer.Ordinal);
            foreach (var (operation, _, response) in group.OrderBy(item => item.Operation.OperationId, StringComparer.Ordinal))
            {
                if (response.Content?.TryGetValue(mediaType, out var srcMedia) == true && srcMedia.Examples is { Count: > 0 } srcExamples)
                {
                    foreach (var (exKey, exObj) in srcExamples)
                    {
                        if (exObj.Value is not { } val)
                        {
                            continue;
                        }
                        var json = val.ToJsonString();
                        if (!distinct.ContainsKey(json))
                        {
                            distinct[json] = (operation.OperationId ?? exKey, val.DeepClone());
                        }
                    }
                }
            }

            if (distinct.Count == 1)
            {
                var singleKey = mediaType == "application/problem+json" ? "problem" : "response";
                media.Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal)
                {
                    [singleKey] = new OpenApiExample { Value = distinct.Values.Single().Value },
                };
            }
            else if (distinct.Count > 1)
            {
                media.Examples = new Dictionary<string, IOpenApiExample>(StringComparer.Ordinal);
                foreach (var (exKey, val) in distinct.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    media.Examples[exKey] = new OpenApiExample { Value = val };
                }
            }
        }

        return merged;
    }

    private static string ResponseComponentBaseName(string status, OpenApiResponse response, OpenApiOperation operation)
    {
        var example = ResponseExampleJson(response);
        var description = response.Description ?? "";
        var schemaId = response.Content?.Values.FirstOrDefault()?.Schema is OpenApiSchemaReference { Reference.Id: { } id } ? id : "";
        return status switch
        {
            "400" => description.Contains("confirmed", StringComparison.Ordinal) ? "BadRequestControl" : "BadRequest",
            "401" => "Unauthorized",
            "403" => ForbiddenName(description, OperationPermission(operation)),
            "404" => response.Content?.ContainsKey("application/problem+json") == true ? "NotFound"
            : schemaId.Length > 0 ? "ControlNotFound" + schemaId.Replace("Response", "", StringComparison.Ordinal)
            : "ControlNotFound",
            "409" => response.Content?.ContainsKey("application/problem+json") == true ? "Conflict"
            : schemaId.Length > 0 ? "ControlConflict" + schemaId.Replace("Response", "", StringComparison.Ordinal)
            : "ControlConflict",
            "413" => "PayloadTooLarge",
            "415" => example.Contains("with a body", StringComparison.Ordinal)
                ? "UnsupportedMediaTypeOptionalBody"
                : "UnsupportedMediaType",
            "422" => "UnprocessableEntity",
            "500" => "InternalServerError",
            "503" => "ServiceUnavailable",
            _ => "Response" + status,
        };
    }

    private static string ForbiddenName(string description, string permission)
    {
        var scope = description.Contains("enabled controls", StringComparison.Ordinal) ? "Control" : "Read";
        var perm = permission switch
        {
            "acta.admin" => "Admin",
            "acta.control" => "Control",
            "acta.enqueue" => "Enqueue",
            "acta.read" => "Read",
            _ => "",
        };
        return scope == perm || perm.Length == 0 ? "Forbidden" + scope : "Forbidden" + scope + perm;
    }

    private static string Pascal(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private static string NextAvailable(string prefix, HashSet<string> used)
    {
        for (var n = 2; ; n++)
        {
            var candidate = prefix + n.ToString(CultureInfo.InvariantCulture);
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }
    }
}

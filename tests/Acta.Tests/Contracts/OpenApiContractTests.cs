using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Acta.AspNetCore;
using Acta.Sqlite;
using Acta.Tests.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit;
using Mount = Acta.Tests.Contracts.ActaOpenApiDocument.Mount;

namespace Acta.Tests.Contracts;

/// <summary>
/// Pins the HTTP contract the way <c>PersistedCodeContractTests</c> pins the code vocabulary: generate the document
/// from the real endpoint graph (<see cref="ActaOpenApiDocument"/>), compare it to the committed file, fail on any drift.
/// Regenerate deliberately with <c>ACTA_EMIT_OPENAPI=1 dotnet test tests/Acta.Tests --filter OpenApiContractTests</c>, then
/// read the diff. The other facts hold the document to what the server reads and writes.
/// </summary>
public sealed partial class OpenApiContractTests
{
    private const string DocumentFile = "docs/reference/openapi.json";
    private const string DocumentV30File = "docs/reference/openapi-3.0.json";

    [Fact]
    public async Task Http_contract_matches_the_committed_document()
    {
        var generated = await ActaOpenApiDocument.GenerateAsync();
        var generatedV30 = await ActaOpenApiDocument.GenerateV30Async();
        await AssertDocumentMatchesAsync(DocumentFile, generated);
        await AssertDocumentMatchesAsync(DocumentV30File, generatedV30);
    }

    private static async Task AssertDocumentMatchesAsync(string relativePath, string generated)
    {
        var path = Path.Combine(RepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));

        if (Environment.GetEnvironmentVariable("ACTA_EMIT_OPENAPI") == "1")
        {
            await File.WriteAllTextAsync(path, Normalize(generated) + "\n", TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(path), $"{relativePath} missing: run with ACTA_EMIT_OPENAPI=1.");
        var committed = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        Assert.True(
            Normalize(committed) == Normalize(generated),
            $"{relativePath} is stale. The HTTP surface changed at "
                + FirstDifference(Normalize(committed), Normalize(generated))
                + " Regenerate: ACTA_EMIT_OPENAPI=1 dotnet test tests/Acta.Tests --filter OpenApiContractTests"
        );
    }

    /// <summary>
    /// Every pattern in both OpenAPI 3.1 and OpenAPI 3.0 contracts stays portable across RE2 (Go), Rust regex,
    /// Java, Python, JavaScript, and .NET: zero lookarounds and zero <c>\uXXXX</c> regex escapes.
    /// </summary>
    [Fact]
    public async Task Every_pattern_is_re2_portable_without_lookaheads()
    {
        var problems = new List<string>();
        var total = 0;
        foreach (
            var (label, json) in new[]
            {
                ("openapi.json", await ActaOpenApiDocument.GenerateAsync()),
                ("openapi-3.0.json", await ActaOpenApiDocument.GenerateV30Async()),
            }
        )
        {
            CollectPatterns(JsonNode.Parse(json)!, label, ref total, problems);
        }

        Assert.True(total > 80, $"only {total} patterns checked; the walk is broken.");
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        static void CollectPatterns(JsonNode? node, string where, ref int count, List<string> problems)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["pattern"]?.GetValue<string>() is { } pattern)
                    {
                        count++;
                        if (
                            pattern.Contains("(?=", StringComparison.Ordinal)
                            || pattern.Contains("(?!", StringComparison.Ordinal)
                            || pattern.Contains("(?<", StringComparison.Ordinal)
                        )
                        {
                            problems.Add($"{where}: lookaround in pattern '{pattern}'.");
                        }
                        if (pattern.Contains(@"\u", StringComparison.Ordinal) || pattern.Contains('\u212A'))
                        {
                            problems.Add($"{where}: non-RE2 Unicode escape or Kelvin sign in pattern '{pattern}'.");
                        }
                        _ = new Regex(pattern, RegexOptions.CultureInvariant);
                    }
                    foreach (var (key, value) in obj)
                    {
                        CollectPatterns(value, $"{where}.{key}", ref count, problems);
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        CollectPatterns(array[i], $"{where}[{i}]", ref count, problems);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// The OpenAPI 3.0 companion document parses back with zero diagnostics and carries zero OpenAPI 3.1 constructs
    /// (no type arrays, no <c>$ref</c> siblings, no <c>license.identifier</c>, no schema <c>examples</c> arrays,
    /// no <c>uint8</c> formats, and no numbered duplicate response components) while matching every path, operationId,
    /// and schema of the OpenAPI 3.1 contract.
    /// </summary>
    [Fact]
    public async Task OpenApi_30_document_is_strictly_valid_v30()
    {
        var v31Text = await ActaOpenApiDocument.GenerateAsync();
        var v30Text = await ActaOpenApiDocument.GenerateV30Async();

        var parsed = OpenApiDocument.Parse(v30Text);
        Assert.NotNull(parsed.Document);
        Assert.Empty(parsed.Diagnostic?.Errors ?? []);
        Assert.Empty(parsed.Diagnostic?.Warnings ?? []);

        var v31 = JsonNode.Parse(v31Text)!;
        var v30 = JsonNode.Parse(v30Text)!;

        Assert.StartsWith("3.0.", v30["openapi"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(v30["info"]!["license"]!["identifier"]);
        Assert.NotNull(v30["info"]!["license"]!["url"]);
        Assert.Equal(ActaOpenApiDocument.ExternalDocsUrl, v30["externalDocs"]!["url"]!.GetValue<string>());
        Assert.True(v30["components"]!["schemas"]!["ProblemDetails"]!["additionalProperties"]!.GetValue<bool>());
        Assert.True(v31["components"]!["schemas"]!["ProblemDetails"]!["additionalProperties"]!.GetValue<bool>());
        Assert.NotNull(v30["components"]!["securitySchemes"]![ActaOpenApiDocument.BearerSecurityScheme]);
        Assert.Equal(2, v30["security"]!.AsArray().Count);

        // No numbered BadRequest2..N or NotFound2..N response clones, and zero multi-content-type responses in either contract.
        foreach (var doc in new[] { v31, v30 })
        {
            var responseNames = Members(doc["components"]?["responses"]).Select(r => r.Key).ToList();
            Assert.DoesNotContain(responseNames, name => Regex.IsMatch(name, @"\d+$"));
            foreach (var (_, item) in Members(doc["paths"]))
            {
                foreach (var (_, op) in Members(item))
                {
                    foreach (var (_, respRaw) in Members(op?["responses"]))
                    {
                        var resp = ResolveComponent(doc, "responses", respRaw);
                        Assert.True((resp?["content"]?.AsObject().Count ?? 0) <= 1);
                    }
                }
            }
        }

        // Exact path, operationId, and schema parity between 3.1 and 3.0.
        Assert.Equal(
            Members(v31["paths"]).Select(p => p.Key).Order(StringComparer.Ordinal),
            Members(v30["paths"]).Select(p => p.Key).Order(StringComparer.Ordinal)
        );
        Assert.Equal(
            Operations(v31Text).Values.Select(o => o["operationId"]!.GetValue<string>()).Order(StringComparer.Ordinal),
            Operations(v30Text).Values.Select(o => o["operationId"]!.GetValue<string>()).Order(StringComparer.Ordinal)
        );
        Assert.Equal(
            Members(v31["components"]!["schemas"]).Select(s => s.Key).Order(StringComparer.Ordinal),
            Members(v30["components"]!["schemas"]).Select(s => s.Key).Order(StringComparer.Ordinal)
        );

        // Strict OpenAPI 3.0 construct checks + binary schema + no uint8 + null-last in 3.1.
        var violations = new List<string>();
        AuditV30(v30, "v30", violations);
        AuditV31(v31, "v31", violations);
        Assert.True(violations.Count == 0, string.Join("\n", violations));

        // OpenAPI 3.0 emits explicit `type` beside `nullable: true` on nullable $ref wrappers (OAS 3.0.3/3.0.4 strictness).
        var v30CancelStatus = v30["components"]!["schemas"]!["CancelJobResponse"]!["properties"]!["status"]!;
        Assert.Equal("string", v30CancelStatus["type"]!.GetValue<string>());
        Assert.True(v30CancelStatus["nullable"]!.GetValue<bool>());
        Assert.NotNull(v30CancelStatus["allOf"]);

        // OpenAPI 3.0 preserves descriptions beside $ref using allOf wrapping.
        var v30CalendarProps = v30["components"]!["schemas"]!["CalendarDefinition"]!["properties"]!;
        foreach (var member in new[] { "from", "minus", "availability" })
        {
            var prop = v30CalendarProps[member]!;
            Assert.NotNull(prop["allOf"]);
            Assert.EndsWith("Required.", prop["description"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        static void AuditV30(JsonNode? node, string where, List<string> violations)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj.ContainsKey("$ref") && obj.Count > 1)
                    {
                        violations.Add($"{where}: $ref sibling keywords present.");
                    }
                    if (obj["type"] is JsonArray)
                    {
                        violations.Add($"{where}: OpenAPI 3.1 type array present.");
                    }
                    if (obj["examples"] is JsonArray)
                    {
                        violations.Add($"{where}: OpenAPI 3.1 schema examples array present.");
                    }
                    if (obj["format"]?.GetValue<string>() == "uint8")
                    {
                        violations.Add($"{where}: non-standard uint8 format present.");
                    }
                    if (obj["oneOf"] is JsonArray)
                    {
                        violations.Add($"{where}: unresolved oneOf present in 3.0.");
                    }
                    if (obj["nullable"]?.GetValue<bool>() == true && obj["type"] is null)
                    {
                        violations.Add($"{where}: nullable: true without explicit type in the same Schema Object.");
                    }
                    foreach (var (key, value) in obj)
                    {
                        AuditV30(value, $"{where}.{key}", violations);
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        AuditV30(array[i], $"{where}[{i}]", violations);
                    }
                    break;
            }
        }

        static void AuditV31(JsonNode? node, string where, List<string> violations)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["type"] is JsonArray { Count: > 1 } types && types[0]?.GetValue<string>() == "null")
                    {
                        violations.Add($"{where}: nullable type array lists null first.");
                    }
                    if (
                        obj["oneOf"] is JsonArray { Count: > 1 } oneOf
                        && oneOf[0] is JsonObject { Count: 1 } firstBranch
                        && firstBranch["type"]?.GetValue<string>() == "null"
                    )
                    {
                        violations.Add($"{where}: nullable oneOf lists null first.");
                    }
                    if (obj["format"]?.GetValue<string>() == "uint8")
                    {
                        violations.Add($"{where}: non-standard uint8 format present.");
                    }
                    if (obj["in"]?.GetValue<string>() == "path" && obj.ContainsKey("example"))
                    {
                        violations.Add($"{where}: path parameter uses singular example instead of examples.");
                    }
                    if (
                        obj.ContainsKey("application/octet-stream")
                        && obj["application/octet-stream"]?["schema"]?["format"]?.GetValue<string>() != "binary"
                    )
                    {
                        violations.Add($"{where}: application/octet-stream missing binary schema.");
                    }
                    foreach (var (key, value) in obj)
                    {
                        AuditV31(value, $"{where}.{key}", violations);
                    }
                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        AuditV31(array[i], $"{where}[{i}]", violations);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Every operation carries a one-line summary, so a reader scanning the document never meets an unexplained action. A
    /// summary is a label that tools show in menus and tables, so it ends without a full stop.
    /// </summary>
    [Fact]
    public async Task Every_operation_carries_a_summary()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var missing = operations
            .Where(operation => string.IsNullOrWhiteSpace(operation.Value["summary"]?.GetValue<string>()))
            .Select(operation => operation.Key);
        var stopped = operations
            .Where(operation => operation.Value["summary"]?.GetValue<string>().TrimEnd().EndsWith('.') == true)
            .Select(operation => operation.Key);

        Assert.True(operations.Count > 60, $"only {operations.Count} operations; the walk is broken.");
        Assert.Empty(missing);
        Assert.Empty(stopped);
    }

    /// <summary>
    /// Integer-typed names the wire may carry. Every one is a value - a counter, a duration, a byte size, a policy number,
    /// a page size, an HTTP status - never an entity identity or a row's id. The set is a literal, so putting a new integer
    /// on the wire is a deliberate edit here that a reviewer sees.
    /// </summary>
    private static readonly HashSet<string> AllowedWireIntegers = new(StringComparer.Ordinal)
    {
        // Counters and the concurrency token.
        "executionNumber",
        "startedExecutionNumber",
        "recordedExecutionNumber",
        "occurrenceCount",
        "executionCount",
        "failureCount",
        "retryCount",
        "outstandingCount",
        "version",
        // The CAS token a patch echoes back: the same counter as "version", read then re-sent.
        "expectedVersion",
        // A calendar family's content versions: the current, the latest, the one a read shows.
        "currentVersion",
        "latestVersion",
        "shownVersion",
        // How many schedules bind a calendar family: a count.
        "dependentCount",
        // The calendar verbs' CAS tokens and the draft to publish: content versions read, then re-sent.
        "expectedLatestVersion",
        "expectedCurrentVersion",
        "candidateVersion",
        // Payload-format discriminators (a persisted-code number, not a row identity).
        "formatId",
        // Which business day of its period a business-day calendar fires on: an ordinal, 1 to 31.
        "nth",
        "inputFormatId",
        "resultFormatId",
        "valueFormatId",
        // Durations, byte sizes, and policy numbers, including their override/effective pairs.
        "inputByteLength",
        "resultByteLength",
        "valueByteLength",
        "durationMs",
        "waitMs",
        "fromMs",
        "toMs",
        "p50Ms",
        "p95Ms",
        "p99Ms",
        "waitP50Ms",
        "waitP95Ms",
        "waitP99Ms",
        "deadlineSeconds",
        "delaySeconds",
        "intervalSeconds",
        "deadlineSecondsEffective",
        "executionTimeoutSeconds",
        "executionTimeoutSecondsEffective",
        "expireAfterSeconds",
        "jobRetentionSeconds",
        "jobRetentionSecondsEffective",
        "maxAttempts",
        "maxAttemptsEffective",
        "maxAttemptsOverride",
        "concurrencyLimit",
        "concurrencyLimitEffective",
        "concurrencyLimitOverride",
        "maxConcurrentExecutors",
        "maxOutstanding",
        "oldestReadyAgeSeconds",
        "scheduleLagSeconds",
        // The operating-system process id a worker runs under: an external value, not an Acta row.
        "processId",
        // Paging and totals.
        "childLimit",
        "limit",
        "pageSize",
        "totalCount",
        "quarantineTotal",
        "schedulesTotal",
        "overdueTotal",
        "workersTotal",
        // Overview and outbox aggregate counts.
        "backlog",
        "deadWorkerCount",
        "dueSoonScheduleCount",
        "executingCount",
        "executorCapacity",
        "failedCount",
        "readyCount",
        "staleWorkerCount",
        "unresolvedAlertCount",
        "unresolvedCriticalAlertCount",
        // RFC 9457 problem details: the HTTP status code.
        "status",
    };

    /// <summary>
    /// Identity nouns 0.9.0 took off the wire. Banned by name whatever their type, because renaming one to a string would
    /// keep the database integer addressable and defeat the point of the refs cut.
    /// </summary>
    private static readonly string[] RetiredIdentityNames =
    [
        "jobId",
        "parentJobId",
        "lineageRootId",
        "workerId",
        "alertId",
        "definitionId",
        "tenantId",
        "namespaceId",
        "jobScheduleId",
        "leasedByWorkerId",
    ];

    // Structural, not a description grep: an integer outside the value allowlist, and a retired identity noun anywhere,
    // because either check alone can be evaded by the other's shape.
    [Fact]
    public async Task No_integer_identities_in_openapi()
    {
        var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;
        var members = new List<WireMember>();

        foreach (var (schemaName, schema) in Members(document["components"]?["schemas"]))
        {
            CollectSchemaMembers(schema, schemaName, members);
        }

        foreach (var (path, operations) in Members(document["paths"]))
        {
            foreach (var placeholder in PathPlaceholders(path))
            {
                members.Add(new WireMember(placeholder, $"path {path}", IsInteger: false));
            }

            foreach (var (method, operation) in Members(operations))
            {
                var where = $"{method.ToUpperInvariant()} {path}";
                foreach (var rawParameter in Elements(operation?["parameters"]))
                {
                    var parameter = ResolveComponent(document, "parameters", rawParameter);
                    if (parameter?["name"] is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var name))
                    {
                        continue;
                    }
                    var schema = parameter["schema"];
                    members.Add(new WireMember(name, where, IsInteger(schema) || IsInteger(schema?["items"])));
                }

                foreach (var (_, media) in Members(operation?["requestBody"]?["content"]))
                {
                    CollectSchemaMembers(media?["schema"], $"{where} request", members);
                }

                foreach (var (statusCode, rawResponse) in Members(operation?["responses"]))
                {
                    var response = ResolveComponent(document, "responses", rawResponse);
                    foreach (var (_, media) in Members(response?["content"]))
                    {
                        CollectSchemaMembers(media?["schema"], $"{where} {statusCode}", members);
                    }
                }
            }
        }

        // A walker that found nothing would pass both checks vacuously.
        Assert.True(members.Count > 100, $"the document walk found only {members.Count} members; the traversal is broken.");

        var unexpectedIntegers = members
            .Where(m => m.IsInteger && !AllowedWireIntegers.Contains(m.Name))
            .Select(m => $"{m.Where}: integer '{m.Name}' is not an allowed wire value")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        var retired = members
            .Where(m => RetiredIdentityNames.Contains(m.Name, StringComparer.Ordinal))
            .Select(m => $"{m.Where}: '{m.Name}' is a retired integer identity")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        Assert.True(
            unexpectedIntegers.Count == 0 && retired.Count == 0,
            "No database integer may be a wire identity. Address the entity by its public ref "
                + "(job_/alr_/wrk_) or its natural key; if the field really is a value, add it to "
                + "AllowedWireIntegers with the reason.\n\n"
                + string.Join("\n", unexpectedIntegers.Concat(retired))
        );
    }

    /// <summary>
    /// The serializer reads and writes numbers as numbers (<c>{"expectedVersion":"3"}</c> is a 400), so no integer offers
    /// a string form or a digit pattern: a generator would otherwise wrap every integer in a union type.
    /// </summary>
    [Fact]
    public async Task No_integer_offers_a_string_form()
    {
        var integers = AllSchemas(JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!)
            .Where(entry => IsInteger(entry.Schema))
            .ToList();
        var unions = integers
            .Where(entry => HasType(entry.Schema, "string") || entry.Schema["pattern"] is not null)
            .Select(entry => entry.Where)
            .ToList();

        Assert.True(integers.Count > 50, $"only {integers.Count} integer schemas; the walk is broken.");
        Assert.True(unions.Count == 0, "Integers documented with a string form:\n" + string.Join("\n", unions));
    }

    [Fact]
    public async Task A_number_in_a_request_body_sent_as_a_string_is_refused()
    {
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using var _ = app;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{FakeJobs.FoundJobRef}/pause")
        {
            Content = new StringContent("""{"expectedVersion":"7"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acta-Control", "true");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    /// Every code family declares a standard JSON Schema <c>enum</c> with the exact wire strings the server writes,
    /// member by member but the zero, so generated clients in every language get strongly-typed enums with compile-time safety
    /// and IDE autocomplete.
    /// </summary>
    [Fact]
    public async Task Every_enum_is_a_string_enum_with_the_values_the_server_writes()
    {
        var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;
        var enums = new List<string>();
        var wrong = new List<string>();
        foreach (var (name, schema) in Members(document["components"]?["schemas"]))
        {
            if (schema?["x-acta-known-values"] is not null)
            {
                wrong.Add($"{name}: still carries x-acta-known-values instead of standard enum");
            }
            if (schema?["enum"] is not JsonArray values)
            {
                if (EnumType(name) is not null)
                {
                    wrong.Add($"{name}: a code family without standard enum");
                }
                continue;
            }

            enums.Add(name);
            if (!HasType(schema, "string"))
            {
                wrong.Add($"{name}: an enum code must be a string");
            }
            var declared = values.Select(v => v!.GetValue<string>()).ToList();
            if (EnumType(name) is not { } type)
            {
                // A problem's reason is no one enum's: A_problem_writes_its_reason_as_the_document_spells_it holds its values to
                // the server's answers.
                if (name != "ProblemReasonCode")
                {
                    wrong.Add($"{name}: enum with no C# enum to check it against");
                }
            }
            else if (!declared.SequenceEqual(Enum.GetNames(type).Where(n => n != "Unspecified").Select(n => Written(type, n))))
            {
                wrong.Add($"{name}: declares [{string.Join(", ", declared)}], not what the server writes");
            }

            var description = schema["description"]?.GetValue<string>() ?? "";
            if (
                declared.Any(value => !description.Contains(value, StringComparison.Ordinal))
                || schema["examples"] as JsonArray is not [JsonValue example]
                || !declared.Contains(example.GetValue<string>())
            )
            {
                wrong.Add($"{name}: its description or example does not show its enum values");
            }
        }

        // No request may send the zero, and no text or example mentions it.
        Assert.DoesNotContain("unspecified", document.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(34, enums.Count);
        Assert.Contains("JobStatusCode", enums);
        Assert.Contains("ControlAction", enums);
        Assert.Contains("ProblemReasonCode", enums);
        Assert.Contains("DbProvider", enums);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// A code filter takes exactly the kebab code the server writes. The member name, an upper-case spelling, the number,
    /// and unspecified, which no row carries, each answer a 400 that names the parameter, on every route a code filter
    /// sits on.
    /// </summary>
    [Fact]
    public async Task A_code_filter_takes_only_its_code()
    {
        var generated = await ActaOpenApiDocument.GenerateAsync();
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var filters = new List<string>();
        var wrong = new List<string>();
        foreach (
            var (key, operation) in Operations(generated).Where(operation => operation.Key.StartsWith("GET ", StringComparison.Ordinal))
        )
        {
            foreach (var parameter in Elements(operation["parameters"]))
            {
                if (
                    parameter?["schema"]?["$ref"]?.GetValue<string>() is not { } reference
                    || EnumType(reference.Split('/')[^1]) is not { } family
                )
                {
                    continue;
                }

                var name = parameter["name"]!.GetValue<string>();
                filters.Add(name);
                var member = Enum.GetValues(family).Cast<Enum>().First(v => Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0);
                var code = ActaOpenApiDocument.WireName(family, member.ToString());
                var path = key[4..]
                    .Replace("{jobRef}", FakeJobs.FoundJobRef.ToString(), StringComparison.Ordinal)
                    .Replace("{jobNamespace}", "billing", StringComparison.Ordinal)
                    .Replace("{jobName}", "send-invoice", StringComparison.Ordinal);
                (string Value, HttpStatusCode Expected)[] spellings =
                [
                    (code, HttpStatusCode.OK),
                    (member.ToString(), HttpStatusCode.BadRequest),
                    (code.ToUpperInvariant(), HttpStatusCode.BadRequest),
                    ("unspecified", HttpStatusCode.BadRequest),
                    (
                        Convert.ToInt64(member, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                        HttpStatusCode.BadRequest
                    ),
                ];
                foreach (var (value, expected) in spellings)
                {
                    var response = await client.GetAsync($"/acta/api{path}?{name}={Uri.EscapeDataString(value)}", ct);
                    var named =
                        response.StatusCode != HttpStatusCode.BadRequest
                        || (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["detail"]?.GetValue<string>() ?? "").Contains(
                            $"'{name}'",
                            StringComparison.Ordinal
                        );
                    if (response.StatusCode != expected || !named)
                    {
                        wrong.Add(
                            $"{key} {name}={value}: answered {(int)response.StatusCode}, expected {(int)expected} naming the parameter."
                        );
                    }
                }
            }
        }

        Assert.Contains("eventCode", filters);
        Assert.Contains("entity", filters);
        Assert.True(filters.Count > 10, $"only {filters.Count} code filters; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // The capabilities read their provider; ActaApiJsonContext writes every other enum.
    private static string Written(Type type, string member) =>
        type == typeof(DbProvider)
            ? GetCapabilitiesEndpoint.ProviderCode(Enum.Parse<DbProvider>(member))
            : ActaOpenApiDocument.WireName(type, member);

    /// <summary>
    /// The capabilities' provider is an open code or null: a host on each provider answers one of its known values.
    /// </summary>
    [Fact]
    public async Task The_capabilities_provider_is_one_of_its_known_values()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;
        var provider = schemas["GetCapabilitiesResponse"]!["properties"]!["provider"]!;
        var known = schemas["DbProvider"]!["enum"]!.AsArray().Select(value => value!.GetValue<string>()).ToList();
        var answered = new List<string>();
        var providers = Enum.GetValues<DbProvider>().Where(each => each != DbProvider.Unspecified).ToList();
        foreach (var each in providers)
        {
            var fakes = new FakeOperations { Provider = each };
            var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
            await using (app)
            {
                var body = JsonNode.Parse(await client.GetStringAsync("/acta/api/v1/capabilities", TestContext.Current.CancellationToken))!;
                answered.Add(body["provider"]!.GetValue<string>());
            }
        }

        Assert.Equal("#/components/schemas/DbProvider", provider["oneOf"]![0]!["$ref"]!.GetValue<string>());
        Assert.Equal("null", provider["oneOf"]![1]!["type"]!.GetValue<string>());
        Assert.Equal(answered, known);
    }

    /// <summary>
    /// A problem's reasonCode is a ProblemReasonCode, whose known values are exactly what the server answers: a refused
    /// enqueue's 409 for each reason, the 400 of a ref addressed to another ledger, the 400 of a named ledger asked with no
    /// header, and the 502 of a ledger that does not answer.
    /// </summary>
    [Fact]
    public async Task A_problem_writes_its_reason_as_the_document_spells_it()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var answered = new List<string>();
        Exception[] refusals =
        [
            .. Enum.GetValues<EnqueueRejectionReason>()
                .Where(reason => reason != EnqueueRejectionReason.Unspecified)
                .Select(reason => new EnqueueRejectedException(reason, "refused")),
            new LedgerMismatchException("refused"),
        ];
        foreach (var refusal in refusals)
        {
            fakes.Jobs.Enqueue = (_, _) => throw refusal;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs")
            {
                Content = new StringContent("""{"jobNamespace":"billing","jobName":"send-invoice"}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("X-Acta-Control", "true");

            var response = await client.SendAsync(request, ct);
            var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;

            Assert.Equal(refusal is LedgerMismatchException ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict, response.StatusCode);
            answered.Add(problem["reasonCode"]!.GetValue<string>());
        }

        // The host's ledger gets a name, and a line whose URL nothing answers at.
        using var down = new DroppingListener();
        fakes.Ledger.Current = new GetLedgerResponse("eu", null, null);
        fakes.Ledger.Lines["us"] = down.Url;
        foreach (var (ledger, status) in new[] { ((string?)null, HttpStatusCode.BadRequest), ("us", HttpStatusCode.BadGateway) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/acta/api/v1/jobs");
            if (ledger is not null)
            {
                request.Headers.Add("X-Acta-Ledger", ledger);
            }

            var response = await client.SendAsync(request, ct);

            Assert.Equal(status, response.StatusCode);
            answered.Add(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!["reasonCode"]!.GetValue<string>());
        }

        Assert.Equal(
            "#/components/schemas/ProblemReasonCode",
            schemas["ProblemDetails"]!["properties"]!["reasonCode"]!["$ref"]!.GetValue<string>()
        );
        Assert.Equal(answered, schemas["ProblemReasonCode"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    /// <summary>
    /// A component is never null itself; a nullable member says so where it uses one. Otherwise a non-null use reads as
    /// nullable in every generated client, and a null in a nullable use matches both branches of its oneOf.
    /// </summary>
    [Fact]
    public async Task No_component_allows_null()
    {
        var components = Members(JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]?["schemas"]).ToList();
        var nullable = components.Where(component => HasType(component.Value, "null")).Select(component => component.Key).ToList();

        Assert.True(components.Count > 100, $"only {components.Count} components; the walk is broken.");
        Assert.True(nullable.Count == 0, "Components that allow null: " + string.Join(", ", nullable));
    }

    /// <summary>Every reference names a component the document carries; a dangling one fails only in a generator.</summary>
    [Fact]
    public async Task Every_reference_resolves()
    {
        var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;
        var references = References(document).Distinct(StringComparer.Ordinal).ToList();
        var dangling = references
            .Where(reference =>
                reference.Split('/') is not ["#", "components", var kind, var name] || document["components"]?[kind]?[name] is null
            )
            .ToList();

        Assert.True(references.Count > 100, $"only {references.Count} distinct references; the walk is broken.");
        Assert.True(dangling.Count == 0, "Dangling references: " + string.Join(", ", dangling));

        static IEnumerable<string> References(JsonNode? node) =>
            node switch
            {
                JsonObject members => members.SelectMany(member =>
                    member.Key == "$ref" && member.Value is JsonValue reference ? [reference.GetValue<string>()] : References(member.Value)
                ),
                JsonArray items => items.SelectMany(References),
                _ => [],
            };
    }

    /// <summary>
    /// A schema with no type says "any value"; only the members no one type describes may say it: a JSON payload's json
    /// in a request, and the signal body, which sits in its operation. A code or a ref rendered empty would type as
    /// <c>any</c> in every generated client.
    /// </summary>
    [Fact]
    public async Task No_empty_schema_outside_the_any_json_members()
    {
        string[] anyJson = ["components.schemas." + ActaOpenApiDocument.JsonValueSchema];
        var schemas = AllSchemas(JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!);
        var empty = schemas.Where(entry => entry.Schema.AsObject().All(p => p.Key is "description")).Select(entry => entry.Where).ToList();

        Assert.True(schemas.Count > 500, $"only {schemas.Count} schemas; the walk is broken.");
        Assert.Equal(anyJson.Order(StringComparer.Ordinal), empty.Where(anyJson.Contains).Order(StringComparer.Ordinal));
        Assert.True(empty.All(anyJson.Contains), "Empty schemas:\n" + string.Join("\n", empty.Where(where => !anyJson.Contains(where))));
    }

    /// <summary>
    /// Raw JSON is represented through the single named <c>JsonValue</c> component (any JSON value, no type keyword),
    /// referenced by the signal body, <c>JobPayloadBody.json</c>, and the raw payload reads so code generators emit
    /// one clean alias instead of anonymous inline types, and the server takes an object, an array, a string, a number,
    /// a boolean, and null in the signal, the enqueue's input, and the input update.
    /// </summary>
    [Fact]
    public async Task Raw_json_is_an_inline_any_json_schema()
    {
        var generated = await ActaOpenApiDocument.GenerateAsync();
        var schemas = JsonNode.Parse(generated)!["components"]!["schemas"]!;
        var operations = Operations(generated);
        var expectedRef = "#/components/schemas/" + ActaOpenApiDocument.JsonValueSchema;
        JsonNode[] refSites =
        [
            operations["POST /v1/jobs/{jobRef}/signals/{signalName}"]["requestBody"]!["content"]!["application/json"]!["schema"]!,
            schemas["JobPayloadBody"]!["properties"]!["json"]!,
        ];

        var fakes = new FakeOperations();
        fakes.Jobs.StoredInput = JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{}"));
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var answers = new List<string>();
        foreach (var value in new[] { """{"invoiceId":1}""", "[1,2]", "\"text\"", "42", "true", "null" })
        {
            var job = FakeJobs.FoundJobRef;
            var enqueue = $$$"""{"jobNamespace":"billing","jobName":"send-invoice","input":{"json":{{{value}}}}}""";
            var update = $$$"""{"input":{"json":{{{value}}}}}""";
            answers.Add($"signal {value}: {await SendControlAsync(client, HttpMethod.Post, $"jobs/{job}/signals/approval", value)}");
            answers.Add($"enqueue {value}: {await SendControlAsync(client, HttpMethod.Post, "jobs", enqueue)}");
            answers.Add($"input {value}: {await SendControlAsync(client, HttpMethod.Put, $"jobs/{job}/input", update)}");
        }

        Assert.Null(schemas["JsonElement"]);
        Assert.Equal(["description"], schemas[ActaOpenApiDocument.JsonValueSchema]!.AsObject().Select(member => member.Key));
        Assert.All(refSites, schema => Assert.Equal(expectedRef, schema["$ref"]?.GetValue<string>()));
        Assert.All(answers, answer => Assert.Matches(": (OK|Created)$", answer));
    }

    /// <summary>
    /// A request's payload holds the rules its schema's description states, since <c>required</c> cannot say them: exactly
    /// one of json and base64, a null json beside base64 counting as left out so a client that writes every member passes,
    /// json any JSON value with null included, a formatId beside json that is JSON's, and base64
    /// with a binary formatId that decodes. It requires nothing and refuses an unknown member by name. The enqueue proves
    /// them, and the input update proves that base64 keeps the job's format.
    /// </summary>
    [Fact]
    public async Task The_payload_envelope_holds_the_rules_its_description_states()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;
        var schema = schemas["JobPayloadBody"]!;
        (string Key, string Sample)[] unknown =
        [
            ("formatName", "\"json\""),
            ("byteLength", "1"),
            ("truncated", "true"),
            ("malformed", "true"),
        ];
        (string Envelope, string Refused)[] enqueues =
        [
            ("""{"json":{"invoiceId":1}}""", ""),
            ("""{"json":{"invoiceId":1},"formatId":1}""", ""),
            ("""{"base64":"AQID","formatId":2}""", ""),
            ("""{"base64":"AQID","formatId":128}""", ""),
            ("""{"json":null}""", ""),
            ("""{"json":null,"base64":"AQID","formatId":2}""", ""),
            ("null", ""),
            ("""{"json":{"invoiceId":1},"formatId":2}""", "formatId"),
            ("""{"base64":"AQID"}""", "formatId"),
            ("""{"base64":"AQID","formatId":1}""", "formatId"),
            ("""{"base64":"AQID","formatId":3}""", "formatId"),
            ("""{"base64":"not base64!","formatId":2}""", "base64"),
            ("""{"json":1,"base64":"AQID","formatId":2}""", "exactly one"),
            ("{}", "exactly one"),
            .. unknown.Select(member => ($$"""{"json":1,"{{member.Key}}":{{member.Sample}}}""", $"'$.input.{member.Key}'")),
        ];
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var wrong = new List<string>();
        foreach (var (envelope, refused) in enqueues)
        {
            var body = $$"""{"jobNamespace":"billing","jobName":"send-invoice","input":{{envelope}}}""";
            await ExpectAsync(
                HttpMethod.Post,
                "jobs",
                body,
                refused.Length == 0 ? HttpStatusCode.Created : HttpStatusCode.BadRequest,
                refused
            );
        }

        var job = $"jobs/{FakeJobs.FoundJobRef}/input";
        fakes.Jobs.StoredInput = JobPayload.FromBytes(JobPayloadFormat.Custom(200, "acme-binary"), [9]);
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"base64":"AQID","formatId":201}}""", HttpStatusCode.BadRequest, "formatId");
        await ExpectAsync(
            HttpMethod.Put,
            job,
            """{"input":{"json":1,"truncated":true}}""",
            HttpStatusCode.BadRequest,
            "'$.input.truncated'"
        );
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"base64":"AQID","formatId":200}}""", HttpStatusCode.OK, "");
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"base64":"AQID","formatId":2}}""", HttpStatusCode.BadRequest, "formatId");
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"json":{"invoiceId":2}}}""", HttpStatusCode.OK, "");
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"json":null}}""", HttpStatusCode.OK, "");
        await ExpectAsync(HttpMethod.Put, job, """{"input":{"base64":"AQID","formatId":2}}""", HttpStatusCode.BadRequest, "base64");

        Assert.All(unknown, member => Assert.Null(schema["properties"]![member.Key]));
        Assert.Empty(Required(schema));
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        Assert.Contains("exactly one of json", schema["description"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Equal(
            [
                "json 7B22696E766F6963654964223A317D",
                "json 7B22696E766F6963654964223A317D",
                "bytes 010203",
                "custom-128 010203",
                "json 6E756C6C",
                "bytes 010203",
                "none ",
            ],
            fakes.Jobs.EnqueueRequests.Select(request => $"{request.Input.Format.Name} {Convert.ToHexString(request.Input.Data.Span)}")
        );
        Assert.Equal(
            ["acme-binary/200 010203", "json/1 7B22696E766F6963654964223A327D", "json/1 6E756C6C"],
            fakes.Jobs.InputUpdateCalls.Select(input => $"{input.Format} {Convert.ToHexString(input.Data.Span)}")
        );

        async Task ExpectAsync(HttpMethod method, string path, string body, HttpStatusCode expected, string named)
        {
            using var response = await SendControlRequestAsync(client, method, path, body);
            var detail =
                expected == HttpStatusCode.BadRequest
                    ? JsonNode
                        .Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                        ?["detail"]?.GetValue<string>()
                        ?? ""
                    : "";
            if (response.StatusCode != expected || !detail.Contains(named, StringComparison.Ordinal))
            {
                wrong.Add(
                    $"{method} {path} {body}: answered {(int)response.StatusCode} ({detail}), expected {(int)expected} naming '{named}'."
                );
            }
        }
    }

    /// <summary>
    /// A response says what the serializer does: a member it omits when null is optional and never null, and every other
    /// member is always present. A client that required an omitted member would throw on every response without it.
    /// </summary>
    [Fact]
    public async Task Response_members_are_required_unless_the_serializer_omits_them()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;

        var detail = schemas["GetJobDetailResponse"]!;
        Assert.DoesNotContain("explain", Required(detail));
        Assert.Contains("job", Required(detail));
        Assert.Equal("#/components/schemas/ExplainJobResponse", detail["properties"]!["explain"]!["$ref"]!.GetValue<string>());

        var checkpoint = schemas["ListJobCheckpointsItem"]!;
        Assert.Contains("valueByteLength", Required(checkpoint));
        Assert.Contains("valueFormatId", Required(checkpoint));

        Assert.Contains("value", Required(schemas["ListTagsItem"]!));
    }

    /// <summary>
    /// A request member is required where the runtime refuses its absence and only there, and a request refuses unknown
    /// members. Each row of <see cref="ActaOpenApiDocument.HandlerRequiredMembers"/> is proven here: the route answers 400
    /// without it and something else with it, on the fake host where the route refuses it and on a SQLite host where only
    /// the operation does.
    /// </summary>
    [Fact]
    public async Task Each_handler_required_member_is_refused_when_absent()
    {
        var found = FakeJobs.FoundJobRef;
        RequiredCase[] byRoute =
        [
            new(
                "EnqueueJobRequest",
                "jobNamespace",
                HttpMethod.Post,
                "jobs",
                """{"jobName":"send-invoice"}""",
                """{"jobNamespace":"billing","jobName":"send-invoice"}"""
            ),
            new(
                "EnqueueJobRequest",
                "jobName",
                HttpMethod.Post,
                "jobs",
                """{"jobNamespace":"billing"}""",
                """{"jobNamespace":"billing","jobName":"send-invoice"}"""
            ),
            new(
                "EnqueueJobsRequest",
                "jobs",
                HttpMethod.Post,
                "jobs/batch",
                """{}""",
                """{"jobs":[{"jobNamespace":"billing","jobName":"send-invoice"}]}"""
            ),
            new(
                "SaveCalendarDraftRequest",
                "definition",
                HttpMethod.Post,
                "calendars/billing/holidays/drafts",
                """{"role":"occurrence","expectedLatestVersion":0}""",
                """{"role":"occurrence","definition":{"kind":"dates"},"expectedLatestVersion":0}"""
            ),
            new(
                "RegisterTenantRequest",
                "tenantName",
                HttpMethod.Post,
                "tenants",
                """{"displayName":"Acme"}""",
                """{"tenantName":"acme","displayName":"Acme"}"""
            ),
            new(
                "UpdateJobInputRequest",
                "input",
                HttpMethod.Put,
                $"jobs/{found}/input",
                """{"reasonMessage":"fix"}""",
                """{"input":{"json":{"invoiceId":1}},"reasonMessage":"fix"}"""
            ),
            new(
                "UpdateNamespaceRequest",
                "expectedVersion",
                HttpMethod.Put,
                "namespaces/billing",
                """{"description":"d"}""",
                """{"description":"d","expectedVersion":3}"""
            ),
            new(
                "UpdateTenantRequest",
                "expectedVersion",
                HttpMethod.Put,
                "tenants/acme",
                """{"description":"d"}""",
                """{"description":"d","expectedVersion":0}"""
            ),
            new(
                "UpdateDefinitionOverridesRequest",
                "expectedVersion",
                HttpMethod.Put,
                "definitions/billing/send-invoice/overrides",
                $$"""{"overrides":{{NoOverrides}}}""",
                $$"""{"overrides":{{NoOverrides}},"expectedVersion":0}"""
            ),
            new(
                "UpdateDefinitionOverridesRequest",
                "overrides",
                HttpMethod.Put,
                "definitions/billing/send-invoice/overrides",
                """{"expectedVersion":0}""",
                $$"""{"overrides":{{NoOverrides}},"expectedVersion":0}"""
            ),
            new(
                "RetireDefinitionRequest",
                "expectedVersion",
                HttpMethod.Post,
                "definitions/billing/send-invoice/retire",
                "{}",
                """{"expectedVersion":0}"""
            ),
            new(
                "PublishCalendarRequest",
                "candidateVersion",
                HttpMethod.Post,
                "calendars/billing/holidays/publish",
                """{"expectedCurrentVersion":0}""",
                """{"candidateVersion":1}"""
            ),
        ];
        RequiredCase[] byOperation =
        [
            new(
                "TagInput",
                "name",
                HttpMethod.Post,
                "jobs",
                $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":"echo","tags":[{"value":"prod"}]}""",
                $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":"echo","tags":[{"name":"env","value":"prod"}]}"""
            ),
            new(
                "SaveCalendarDraftRequest",
                "role",
                HttpMethod.Post,
                $"calendars/{SqliteNamespace}/holidays/drafts",
                """{"definition":{"kind":"dates"},"expectedLatestVersion":0}""",
                """{"role":"occurrence","definition":{"kind":"dates"},"expectedLatestVersion":0}"""
            ),
        ];

        var refusals = new List<string>();
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using (app)
        {
            await AssertRefusedAsync(client, byRoute, refusals);
        }
        await WithSqliteHostAsync(client => AssertRefusedAsync(client, byOperation, refusals));

        Assert.True(refusals.Count == 0, string.Join("\n", refusals));
        Assert.Equal(
            ActaOpenApiDocument
                .HandlerRequiredMembers.SelectMany(row => row.Value.Select(member => $"{row.Key}.{member}"))
                .Order(StringComparer.Ordinal),
            byRoute.Concat(byOperation).Select(c => $"{c.Schema}.{c.Member}").Order(StringComparer.Ordinal)
        );
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;
        Assert.Equal(["jobNamespace", "jobName"], Required(schemas["EnqueueJobRequest"]!));
        Assert.False(schemas["EnqueueJobRequest"]!["additionalProperties"]!.GetValue<bool>());
        Assert.False(schemas["PauseJobRequest"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(["status"], Required(schemas["ProblemDetails"]!));
        Assert.Empty(Required(schemas["UpsertTagRequest"]!));
        Assert.Equal(["priority"], Required(schemas["ReprioritizeJobRequest"]!));
    }

    /// <summary>
    /// A definition nobody has edited is at version 0, its first real version, so an overrides update or a retire that
    /// leaves the version out is refused rather than matching it, and one that sends the version applies.
    /// </summary>
    [Fact]
    public async Task An_omitted_expected_version_never_matches_a_definition()
    {
        var answers = new List<HttpStatusCode>();
        await WithSqliteHostAsync(async client =>
        {
            var definition = $"definitions/{SqliteNamespace}/add-numbers";
            answers.Add(await SendControlAsync(client, HttpMethod.Put, definition + "/overrides", $$"""{"overrides":{{NoOverrides}}}"""));
            answers.Add(
                await SendControlAsync(
                    client,
                    HttpMethod.Put,
                    definition + "/overrides",
                    $$"""{"overrides":{{NoOverrides}},"expectedVersion":0}"""
                )
            );
            answers.Add(await SendControlAsync(client, HttpMethod.Post, definition + "/retire", "{}"));
            answers.Add(await SendControlAsync(client, HttpMethod.Post, definition + "/retire", """{"expectedVersion":1}"""));
        });

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.OK], answers);
    }

    /// <summary>The members of a definition's overrides, as the wire names them.</summary>
    private static readonly string[] OverrideMembers =
    [
        "priority",
        "maxAttempts",
        "concurrencyLimit",
        "rateLimit",
        "backoff",
        "executionTimeoutSeconds",
        "deadlineSeconds",
        "deadlineBehavior",
        "jobRetentionSeconds",
        "eventRecording",
        "alertProfile",
        "alertChannelName",
        "runbookUrl",
        "displayName",
        "description",
    ];

    public static TheoryData<string> OverrideMemberCases => [.. OverrideMembers];

    /// <summary>Every override null: the overrides an update sends to clear them all.</summary>
    private static readonly string NoOverrides = JsonSerializer.Serialize(
        new DefinitionPolicyOverrides(),
        ActaApiJsonContext.Default.DefinitionPolicyOverrides
    );

    /// <summary>
    /// The definition read and the overrides update share one overrides schema: it requires every member, each still
    /// nullable, stays open for forward-compatible responses, and the read carries no override beside it.
    /// </summary>
    [Fact]
    public async Task The_definition_read_and_the_overrides_update_share_one_overrides_schema()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!;
        var overrides = schemas["DefinitionPolicyOverrides"]!;
        var read = schemas["GetDefinitionResponse"]!["properties"]!;
        static bool Nullable(JsonNode member) =>
            Elements(member["type"])
                .Concat(Elements(member["oneOf"]).Select(branch => branch?["type"]))
                .Any(type => type?.GetValue<string>() == "null");

        Assert.Equal(OverrideMembers.Order(StringComparer.Ordinal), Required(overrides).Order(StringComparer.Ordinal));
        Assert.All(OverrideMembers, member => Assert.True(Nullable(overrides["properties"]![member]!), $"{member} is not nullable."));
        Assert.Null(overrides["additionalProperties"]);
        Assert.Equal("#/components/schemas/DefinitionPolicyOverrides", read["overrides"]!["$ref"]!.GetValue<string>());
        Assert.Equal(
            "#/components/schemas/DefinitionPolicyOverrides",
            schemas["UpdateDefinitionOverridesRequest"]!["properties"]!["overrides"]!["$ref"]!.GetValue<string>()
        );
        Assert.Contains("overrides", Required(schemas["GetDefinitionResponse"]!));
        Assert.DoesNotContain(read.AsObject(), member => member.Key.EndsWith("Override", StringComparison.Ordinal));
    }

    /// <summary>
    /// No schema reachable from any operation response in OpenAPI 3.1 or 3.0 forbids additionalProperties, so a 1.0
    /// client tolerates additive fields introduced by later 1.x servers.
    /// </summary>
    [Fact]
    public async Task No_schema_reachable_from_a_response_forbids_additional_properties()
    {
        foreach (
            var (label, json) in new[]
            {
                ("openapi.json", await ActaOpenApiDocument.GenerateAsync()),
                ("openapi-3.0.json", await ActaOpenApiDocument.GenerateV30Async()),
            }
        )
        {
            var document = JsonNode.Parse(json)!;
            var components = document["components"]!["schemas"]!.AsObject();
            var visitedSchemas = new HashSet<string>(StringComparer.Ordinal);
            var violations = new List<string>();

            foreach (var (key, operation) in Operations(json))
            {
                foreach (var (status, responseRaw) in Members(operation["responses"]))
                {
                    var response = ResolveComponent(document, "responses", responseRaw);
                    foreach (var (mediaType, media) in Members(response?["content"]))
                    {
                        WalkResponseSchema(media?["schema"], $"{label} {key} {status} {mediaType}", components, visitedSchemas, violations);
                    }
                }
            }

            foreach (var (responseName, response) in Members(document["components"]?["responses"]))
            {
                foreach (var (mediaType, media) in Members(response?["content"]))
                {
                    WalkResponseSchema(
                        media?["schema"],
                        $"{label} components.responses.{responseName} {mediaType}",
                        components,
                        visitedSchemas,
                        violations
                    );
                }
            }

            Assert.True(violations.Count == 0, string.Join("\n", violations));
            foreach (
                var expected in new[]
                {
                    "GetCalendarResponse",
                    "CalendarDefinition",
                    "CalendarWeeklyRule",
                    "CalendarExcludedRange",
                    "GetDefinitionResponse",
                    "DefinitionPolicyOverrides",
                    "ProblemDetails",
                    "RemoveTagResponse",
                    "UpsertTagResponse",
                }
            )
            {
                Assert.Contains(expected, visitedSchemas);
            }
        }

        static void WalkResponseSchema(
            JsonNode? node,
            string where,
            JsonObject components,
            HashSet<string> visitedSchemas,
            List<string> violations
        )
        {
            if (node is not JsonObject obj)
            {
                return;
            }

            if (obj["additionalProperties"] is JsonValue value && value.TryGetValue<bool>(out var allowed) && !allowed)
            {
                violations.Add($"{where}: response-reachable schema sets additionalProperties: false.");
            }

            if (obj["$ref"]?.GetValue<string>() is { } reference && reference.StartsWith("#/components/schemas/", StringComparison.Ordinal))
            {
                var name = reference["#/components/schemas/".Length..];
                if (visitedSchemas.Add(name) && components[name] is { } target)
                {
                    WalkResponseSchema(target, $"components.schemas.{name}", components, visitedSchemas, violations);
                }
            }

            foreach (var (prop, propSchema) in Members(obj["properties"]))
            {
                WalkResponseSchema(propSchema, $"{where}.{prop}", components, visitedSchemas, violations);
            }

            WalkResponseSchema(obj["items"], $"{where}[]", components, visitedSchemas, violations);
            if (obj["additionalProperties"] is JsonObject additional)
            {
                WalkResponseSchema(additional, $"{where}{{}}", components, visitedSchemas, violations);
            }

            foreach (var keyword in CompositionKeywords)
            {
                var i = 0;
                foreach (var branch in Elements(obj[keyword]))
                {
                    WalkResponseSchema(branch, $"{where}.{keyword}[{i++}]", components, visitedSchemas, violations);
                }
            }
        }
    }

    /// <summary>
    /// The overrides update takes every override, so a body that leaves one out answers 400 naming it, where it would
    /// otherwise clear that override.
    /// </summary>
    [Theory]
    [MemberData(nameof(OverrideMemberCases))]
    public async Task An_overrides_update_that_leaves_an_override_out_is_refused_naming_it(string member)
    {
        var overrides = JsonNode.Parse(NoOverrides)!.AsObject();
        Assert.True(overrides.Remove(member));
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using var _ = app;

        using var response = await SendControlRequestAsync(
            client,
            HttpMethod.Put,
            "definitions/billing/send-invoice/overrides",
            $$"""{"overrides":{{overrides.ToJsonString()}},"expectedVersion":1}"""
        );
        var detail = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))?["detail"];

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            $"The control request body leaves out '$.overrides.{member}', which this endpoint requires.",
            detail?.GetValue<string>()
        );
    }

    /// <summary>A body that carries every override, nulls included, is applied with exactly the overrides it carries.</summary>
    [Fact]
    public async Task An_overrides_update_that_carries_every_override_is_applied()
    {
        var fakes = new FakeOperations();
        var received = new List<DefinitionPolicyOverrides>();
        var update = fakes.Definitions.UpdateOverrides;
        fakes.Definitions.UpdateOverrides = (jobNamespace, jobName, expectedVersion, overrides, reason, actor, ct) =>
        {
            received.Add(overrides);
            return update(jobNamespace, jobName, expectedVersion, overrides, reason, actor, ct);
        };
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var sent = new DefinitionPolicyOverrides(MaxAttempts: 5, RateLimit: "10/s", DeadlineBehavior: DeadlineBehaviorCode.Advisory);
        var overrides = JsonSerializer.Serialize(sent, ActaApiJsonContext.Default.DefinitionPolicyOverrides);

        var status = await SendControlAsync(
            client,
            HttpMethod.Put,
            "definitions/billing/send-invoice/overrides",
            $$"""{"overrides":{{overrides}},"expectedVersion":1}"""
        );

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(sent, Assert.Single(received));
    }

    /// <summary>
    /// The definition read answers its overrides in the shape the update takes, each in its own member: the overrides an
    /// update stored read back as sent, and that read, sent back as it is, is applied and changes no override and no value
    /// in force.
    /// </summary>
    [Fact]
    public async Task A_definitions_overrides_read_back_and_sent_back_change_nothing()
    {
        const string stored = """
            {"priority":"high","maxAttempts":7,"concurrencyLimit":4,"rateLimit":"10/s","backoff":"5s..9m x4 ~20%",
            "executionTimeoutSeconds":33,"deadlineSeconds":444,"deadlineBehavior":"advisory","jobRetentionSeconds":555,
            "eventRecording":"audit","alertProfile":"on-final-failure","alertChannelName":"ops-pager",
            "runbookUrl":"https://runbooks.example.com/add-numbers","displayName":"Add numbers","description":"Adds two numbers."}
            """;
        var reads = new List<JsonNode>();
        var answers = new List<HttpStatusCode>();
        await WithSqliteHostAsync(async client =>
        {
            var definition = $"definitions/{SqliteNamespace}/add-numbers";
            async Task<JsonNode> ReadAsync() =>
                JsonNode.Parse(await client.GetStringAsync("/acta/api/v1/" + definition, TestContext.Current.CancellationToken))!;
            async Task UpdateAsync(string overrides, JsonNode version) =>
                answers.Add(
                    await SendControlAsync(
                        client,
                        HttpMethod.Put,
                        definition + "/overrides",
                        $$"""{"overrides":{{overrides}},"expectedVersion":{{version.ToJsonString()}}}"""
                    )
                );

            await UpdateAsync(stored, (await ReadAsync())["version"]!);
            reads.Add(await ReadAsync());
            await UpdateAsync(reads[0]["overrides"]!.ToJsonString(), reads[0]["version"]!);
            reads.Add(await ReadAsync());
        });
        static JsonObject InForce(JsonNode read) =>
            new(
                read.AsObject()
                    .Where(member => member.Key.EndsWith("Effective", StringComparison.Ordinal))
                    .Select(member => KeyValuePair.Create(member.Key, member.Value?.DeepClone()))
            );

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], answers);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored), reads[0]["overrides"]), reads[0]["overrides"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(reads[0]["overrides"], reads[1]["overrides"]), reads[1]["overrides"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(InForce(reads[0]), InForce(reads[1])), InForce(reads[1]).ToJsonString());
        Assert.Equal(15, InForce(reads[0]).Count);
    }

    /// <summary>
    /// A calendar read embeds its definition as the JSON object the draft took, its text the stored bytes: compact, the keys
    /// in the order sent, each escape as the store wrote it, and without the $schema the draft named. Both reads carry it,
    /// the document types it as a calendar definition, and the read's definition, sent back as it is, is the same content:
    /// the draft answers already-in-state with that version.
    /// </summary>
    [Fact]
    public async Task A_calendar_read_embeds_its_stored_definition_which_a_draft_takes_back()
    {
        const string named = """ "$schema" : "https://useacta.net/schemas/calendar-definition-v1.json", """;
        const string sent = $$"""
            { {{named}} "timeZone" : "UTC", "kind" : "daily-local-time", "description" : "Caf\u00e9 <closed>", "times" : [ "09:00" ] }
            """;
        var compiled = CalendarDefinition.Compile(CalendarRoleCode.Occurrence, sent);
        var stored = Encoding.UTF8.GetString(compiled.CanonicalJson.Span);
        var schema = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!["GetCalendarResponse"]!;
        var drafts = new List<string>();
        var definitions = new List<string>();
        await WithSqliteHostAsync(async client =>
        {
            var ct = TestContext.Current.CancellationToken;
            var family = $"calendars/{SqliteNamespace}/pay-days";
            async Task DraftAsync(string definition, int expectedLatestVersion)
            {
                using var answer = await SendControlRequestAsync(
                    client,
                    HttpMethod.Post,
                    family + "/drafts",
                    $$"""{"role":"occurrence","definition":{{definition}},"expectedLatestVersion":{{expectedLatestVersion}}}"""
                );
                drafts.Add($"{(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync(ct)}");
            }
            async Task<JsonElement> ReadAsync(string path)
            {
                using var read = JsonDocument.Parse(await client.GetStringAsync("/acta/api/v1/" + path, ct));
                return read.RootElement.Clone();
            }

            await DraftAsync(sent, 0);
            var head = await ReadAsync(family);
            var detail = await ReadAsync(family + "/detail");
            definitions.Add(head.GetProperty("definition").GetRawText());
            definitions.Add(detail.GetProperty("calendar").GetProperty("definition").GetRawText());
            await DraftAsync(definitions[0], head.GetProperty("latestVersion").GetInt32());
        });
        Assert.Equal([stored, stored], definitions);
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse(sent.Replace(named, "", StringComparison.Ordinal)), JsonNode.Parse(definitions[0])),
            definitions[0]
        );
        Assert.Equal("#/components/schemas/CalendarDefinition", schema["properties"]!["definition"]!["$ref"]!.GetValue<string>());
        Assert.Equal(
            [
                $$"""201 {"action":"applied","version":1,"contentHash":"{{compiled.ContentHash}}","problems":[]}""",
                $$"""200 {"action":"already-in-state","version":1,"contentHash":"{{compiled.ContentHash}}","problems":[]}""",
            ],
            drafts
        );
    }

    /// <summary>
    /// A full replace is a PUT: the tenant and namespace updates clear what their body leaves out, and the definition
    /// overrides update takes every override, so the document lists them under PUT and no PATCH, and the PATCH each had
    /// reaches no route.
    /// </summary>
    [Fact]
    public async Task A_full_replace_is_a_put()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using var _ = app;
        var patches = new List<HttpStatusCode>();
        foreach (var path in new[] { "tenants/cust-001", "namespaces/billing", "definitions/billing/send-invoice" })
        {
            patches.Add(await SendControlAsync(client, HttpMethod.Patch, path, """{"expectedVersion":1,"overrides":{}}"""));
        }

        Assert.DoesNotContain(operations.Keys, key => key.StartsWith("PATCH ", StringComparison.Ordinal));
        Assert.Equal("updateTenant", operations["PUT /v1/tenants/{tenantName}"]["operationId"]!.GetValue<string>());
        Assert.Equal("updateNamespace", operations["PUT /v1/namespaces/{jobNamespace}"]["operationId"]!.GetValue<string>());
        Assert.Equal(
            "updateDefinitionOverrides",
            operations["PUT /v1/definitions/{jobNamespace}/{jobName}/overrides"]["operationId"]!.GetValue<string>()
        );
        Assert.All(patches, status => Assert.True(status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{status}"));
    }

    /// <summary>
    /// A tag is upserted by its name: one PUT per owner, the name in the path normalized as every tag name is, and a body
    /// of the value alone, so a name in the body is an unknown member. The POST that took the name in its body is gone.
    /// </summary>
    [Fact]
    public async Task A_tag_is_upserted_by_its_name()
    {
        var generated = await ActaOpenApiDocument.GenerateAsync();
        var operations = Operations(generated);
        var schema = JsonNode.Parse(generated)!["components"]!["schemas"]!["UpsertTagRequest"]!;
        string[] owners = [$"jobs/{SqliteJob}", $"namespaces/{SqliteNamespace}", "tenants/acme", $"definitions/{SqliteNamespace}/echo"];
        var answers = new List<string>();
        await WithSqliteHostAsync(async client =>
        {
            var ct = TestContext.Current.CancellationToken;
            await SendControlAsync(client, HttpMethod.Post, "tenants", """{"tenantName":"acme"}""");
            using var enqueued = await SendControlRequestAsync(
                client,
                HttpMethod.Post,
                "jobs",
                $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":"echo","idempotencyKey":"tag-probe"}"""
            );
            var jobRef = JsonNode.Parse(await enqueued.Content.ReadAsStringAsync(ct))!["jobRef"]!.GetValue<string>();
            foreach (var owner in owners.Select(owner => owner.Replace(SqliteJob, jobRef, StringComparison.Ordinal)))
            {
                var upsert = await SendControlAsync(client, HttpMethod.Put, $"{owner}/tags/Env.Region", """{"value":"EU West"}""");
                using var named = await SendControlRequestAsync(
                    client,
                    HttpMethod.Put,
                    $"{owner}/tags/env",
                    """{"name":"env","value":"x"}"""
                );
                var post = await SendControlAsync(client, HttpMethod.Post, $"{owner}/tags", """{"name":"env","value":"x"}""");
                var tags = JsonNode.Parse(await client.GetStringAsync($"/acta/api/v1/{owner}/tags", ct))!["items"]!.AsArray();
                var detail = JsonNode.Parse(await named.Content.ReadAsStringAsync(ct))?["detail"]?.GetValue<string>() ?? "";
                var postGone = post is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;
                answers.Add(
                    $"{(int)upsert} {(int)named.StatusCode} {detail.Contains("'$.name'", StringComparison.Ordinal)} {postGone} "
                        + string.Join(",", tags.Select(tag => $"{tag!["name"]!.GetValue<string>()}={tag["value"]!.GetValue<string>()}"))
                );
            }
        });

        Assert.Equal(Enumerable.Repeat("200 400 True True env.region=EU West", owners.Length), answers);
        Assert.Equal(["value"], schema["properties"]!.AsObject().Select(member => member.Key));
        Assert.Equal(
            ["upsertJobTag", "upsertNamespaceTag", "upsertTenantTag", "upsertDefinitionTag"],
            TagOwnerRoutes.Select(owner => operations[$"PUT /v1/{owner}/tags/{{tagName}}"]["operationId"]!.GetValue<string>())
        );
        Assert.DoesNotContain(operations.Keys, key =>
            key.StartsWith("POST ", StringComparison.Ordinal) && key.EndsWith("/tags", StringComparison.Ordinal)
        );
    }

    private static readonly string[] TagOwnerRoutes =
    [
        "jobs/{jobRef}",
        "namespaces/{jobNamespace}",
        "tenants/{tenantName}",
        "definitions/{jobNamespace}/{jobName}",
    ];

    private const string SqliteNamespace = "openapi-probe";

    private const string SqliteJob = "{job}";

    /// <summary>One required member: a body without it, and the same body with it.</summary>
    private sealed record RequiredCase(string Schema, string Member, HttpMethod Method, string Path, string Absent, string Present);

    // Sends each case's body without its member, then with it, as confirmed controls: the first must answer a 400 naming
    // the member and the second anything else, so the member and nothing beside it is what the route refuses. The detail
    // names the member as a whole word, so a member never matches inside a longer name: its wire name where the route
    // refuses it, or its C# name where an operation's argument check does (request.Tags[0].Name).
    private static async Task AssertRefusedAsync(HttpClient client, RequiredCase[] cases, List<string> refusals)
    {
        foreach (var (schema, member, method, path, absent, present) in cases)
        {
            using var without = await SendControlRequestAsync(client, method, path, absent);
            var detail = JsonNode
                .Parse(await without.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                ?["detail"]?.GetValue<string>()
                ?? "";
            var named = $@"\b(?:{Regex.Escape(member)}|{Regex.Escape(char.ToUpperInvariant(member[0]) + member[1..])})\b";
            if (without.StatusCode != HttpStatusCode.BadRequest || !Regex.IsMatch(detail, named))
            {
                refusals.Add($"{schema}.{member}: {method} {path} without it answered {(int)without.StatusCode} ({detail}).");
            }
            if (await SendControlAsync(client, method, path, present) == HttpStatusCode.BadRequest)
            {
                refusals.Add($"{schema}.{member}: {method} {path} with it answered 400 too.");
            }
        }
    }

    private static async Task<HttpStatusCode> SendControlAsync(HttpClient client, HttpMethod method, string path, string body)
    {
        using var response = await SendControlRequestAsync(client, method, path, body);
        return response.StatusCode;
    }

    private static async Task<HttpResponseMessage> SendControlRequestAsync(HttpClient client, HttpMethod method, string path, string body)
    {
        using var request = new HttpRequestMessage(method, "/acta/api/v1/" + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acta-Control", "true");
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    // A real Acta over a throwaway SQLite file, for what only an operation refuses: the fakes accept anything. Its first
    // deploy gives the ledger the name given, or none.
    private static async Task WithSqliteHostAsync(Func<HttpClient, Task> act, string? ledgerName = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-openapi-{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.UseActa(j =>
        {
            j.UseSqlite(o =>
            {
                o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
                o.MigrateOnStartup = true;
                o.LedgerName = ledgerName;
            });
            j.OverrideNamespace<TestJobs.TestJobsManifest>(SqliteNamespace);
            j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
        });
        builder.Services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
        var app = builder.Build();
        app.MapActa("/acta", o => o.EnableControls = true);
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            var client = app.GetTestClient();
            if (ledgerName is not null)
            {
                // A named ledger answers a request that names it.
                client.DefaultRequestHeaders.Add("X-Acta-Ledger", ledgerName);
            }

            await act(client);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    [GeneratedRegex("^[a-z][A-Za-z0-9]*$")]
    private static partial Regex OperationIdShape();

    /// <summary>
    /// Every operation of the committed document names the one permission it needs in <c>x-acta-permission</c>: every read
    /// needs <c>acta.read</c> and nothing else does, and the enqueue alone needs <c>acta.enqueue</c>.
    /// </summary>
    [Fact]
    public void Every_operation_names_its_permission_and_only_a_read_needs_read()
    {
        var committed = File.ReadAllText(Path.Combine(RepoRoot(), DocumentFile.Replace('/', Path.DirectorySeparatorChar)));
        var operations = Operations(committed)
            .Select(operation =>
                (
                    operation.Key,
                    Id: operation.Value["operationId"]?.GetValue<string>(),
                    Permission: operation.Value[ActaOpenApiDocument.PermissionExtension]?.GetValue<string>()
                )
            )
            .ToList();
        string[] permissions = [ActaPermissions.Read, ActaPermissions.Enqueue, ActaPermissions.Control, ActaPermissions.Admin];

        Assert.True(operations.Count > 60, $"only {operations.Count} operations; the walk is broken.");
        Assert.All(operations, operation => Assert.Contains(operation.Permission, permissions));
        Assert.All(operations, operation =>
            Assert.True(
                operation.Key.StartsWith("GET ", StringComparison.Ordinal) == (operation.Permission == ActaPermissions.Read),
                $"{operation.Key} needs {operation.Permission}."
            )
        );
        Assert.Equal(
            ["enqueueJob", "enqueueJobs"],
            operations.Where(operation => operation.Permission == ActaPermissions.Enqueue).Select(o => o.Id).Order(StringComparer.Ordinal)
        );
    }

    // OperationNameTests holds each id to its operation's name; here every operation of the document carries one, once.
    [Fact]
    public async Task Every_operation_has_a_unique_camel_case_id()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var ids = operations.Select(operation => operation.Value["operationId"]?.GetValue<string>() ?? "").ToList();

        Assert.True(ids.Count > 60, $"only {ids.Count} operations carry an id; the walk is broken.");
        Assert.All(ids, id => Assert.Matches(OperationIdShape(), id));
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("pauseJob", operations["POST /v1/jobs/{jobRef}/pause"]["operationId"]!.GetValue<string>());
    }

    /// <summary>
    /// Paths read below the mount's API root, which the one server names: a client's base URL picks the mount, and the
    /// same generated client serves any mount.
    /// </summary>
    [Fact]
    public async Task Paths_sit_below_the_mount_api_root_the_server_names()
    {
        var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;

        var paths = Members(document["paths"]).ToList();

        Assert.Equal("/acta/api", Assert.Single(document["servers"]!.AsArray())!["url"]!.GetValue<string>());
        Assert.True(paths.Count > 50, $"only {paths.Count} paths; the walk is broken.");
        Assert.All(paths, path => Assert.StartsWith("/v1/", path.Key, StringComparison.Ordinal));
    }

    /// <summary>
    /// A host that mounts the API twice gets a document per mount: the read-only one lists every operation, its controls
    /// included since they answer 403 there, with the ids the control mount's document gives them. No operation lists the
    /// confirmation as a parameter: a mount whose controls require it adds the rule to its introduction, with its own header
    /// name, and a mount without controls or with confirmation off does not. A mount named like the version segment
    /// documents the same operations under the same ids.
    /// </summary>
    [Fact]
    public async Task Each_mount_documents_its_own_operations_with_shared_ids_and_its_own_confirmation()
    {
        var documents = await ActaOpenApiDocument.GenerateAsync(
            new Mount("/acta", Controls: true),
            new Mount("/ops", Controls: false),
            new Mount("/plain", Controls: true, RequireConfirmation: false),
            new Mount("/v1", Controls: true, ConfirmationHeaderName: "X-Ops-Confirm")
        );
        var control = Operations(documents["/acta"]);
        var readOnly = Operations(documents["/ops"]);
        var versionNamed = Operations(documents["/v1"]);

        Assert.Equal("/ops/api", JsonNode.Parse(documents["/ops"])!["servers"]![0]!["url"]!.GetValue<string>());
        Assert.Equal("/v1/api", JsonNode.Parse(documents["/v1"])!["servers"]![0]!["url"]!.GetValue<string>());
        Assert.Equal(
            control.Select(operation => $"{operation.Key} {operation.Value["operationId"]}").Order(StringComparer.Ordinal),
            versionNamed.Select(operation => $"{operation.Key} {operation.Value["operationId"]}").Order(StringComparer.Ordinal)
        );
        Assert.Equal(
            control.Select(operation => $"{operation.Key} {operation.Value["operationId"]}").Order(StringComparer.Ordinal),
            readOnly.Select(operation => $"{operation.Key} {operation.Value["operationId"]}").Order(StringComparer.Ordinal)
        );

        foreach (var (pattern, document) in documents)
        {
            var parsed = JsonNode.Parse(document)!;
            var headerParams = Members(parsed["components"]?["parameters"])
                .Where(entry => entry.Value?["in"]?.GetValue<string>() == "header")
                .ToDictionary(entry => entry.Key, entry => entry.Value!["name"]!.GetValue<string>(), StringComparer.Ordinal);
            Assert.Equal("X-Acta-Ledger", headerParams[ActaOpenApiDocument.LedgerHeaderParameter]);
            var expectsConfirm = pattern is "/acta" or "/v1";
            if (expectsConfirm)
            {
                var expectedHeader = pattern == "/v1" ? "X-Ops-Confirm" : "X-Acta-Control";
                Assert.Equal(expectedHeader, headerParams[ActaOpenApiDocument.ControlConfirmationHeaderParameter]);
            }
            else
            {
                Assert.False(headerParams.ContainsKey(ActaOpenApiDocument.ControlConfirmationHeaderParameter));
            }
        }

        var plain = Introduction(documents["/plain"]);
        Assert.Equal(plain, Introduction(documents["/ops"]));
        Assert.DoesNotContain("cross-site", plain, StringComparison.Ordinal);
        Assert.Equal(
            plain
                + "\n\nA call that changes something must show that it is no cross-site form post, in one of three ways: the header "
                + "X-Acta-Control: true, a JSON content type, or a Bearer authorization header. A client that sends a JSON body or a "
                + "bearer token passes without doing anything more; for a call with no body and no bearer token, send the header.",
            Introduction(documents["/acta"])
        );
        Assert.Equal(
            Introduction(documents["/acta"]).Replace("X-Acta-Control", "X-Ops-Confirm", StringComparison.Ordinal),
            Introduction(documents["/v1"])
        );
    }

    private static string Introduction(string document) => JsonNode.Parse(document)!["info"]!["description"]!.GetValue<string>();

    [Fact]
    public async Task The_enqueue_documents_its_location_header_on_both_successes_and_a_request_example()
    {
        var enqueue = Operations(await ActaOpenApiDocument.GenerateAsync())["POST /v1/jobs"];

        foreach (var code in new[] { "201", "200" })
        {
            Assert.NotNull(enqueue["responses"]![code]!["headers"]!["Location"]);
        }
        var example = enqueue["requestBody"]!["content"]!["application/json"]!["examples"]!["enqueueJob"]!["value"]!;
        Assert.Equal("send-invoice", example["jobName"]!.GetValue<string>());
    }

    /// <summary>
    /// Each JSON request body and each JSON 200 carries one example, the request the host over the staged fakes accepted
    /// and the body it answered (<see cref="OpenApiExamples"/>), as does the success of a route whose success is not a 200,
    /// such as an outbox verb's 202, and each error with a body, a problem document or a control's response. Each example
    /// present, whatever its status, is a value its schema allows, its bounds and patterns included, so an example that
    /// drifts from its schema fails here rather than in a reader's client.
    /// </summary>
    [Fact]
    public async Task Every_example_is_a_value_its_schema_allows()
    {
        var generated = await ActaOpenApiDocument.GenerateAsync();
        var schemas = JsonNode.Parse(generated)!["components"]!["schemas"]!.AsObject();
        var wrong = new List<string>();
        var checkedAt = new List<string>();
        foreach (var (key, operation) in Operations(generated))
        {
            (string Where, JsonNode? Media, bool Expected)[] bodies =
            [
                ($"{key} request", operation["requestBody"]?["content"]?["application/json"], true),
                .. Members(operation["responses"])
                    .Select(response =>
                        (
                            $"{key} {response.Key}",
                            response.Value?["content"]?["application/json"] ?? response.Value?["content"]?["application/problem+json"],
                            response.Key == "200" || response.Key[0] is '4' or '5' || response.Key == "default"
                        )
                    ),
            ];
            foreach (var (where, media, expected) in bodies)
            {
                if (media is null || (media["examples"] is null && !expected))
                {
                    continue;
                }
                if (media["examples"] is not JsonObject { Count: >= 1 } named)
                {
                    wrong.Add($"{where}: carries no example.");
                    continue;
                }
                checkedAt.Add(where);
                foreach (var (exampleKey, example) in named)
                {
                    Describe(example!["value"], media["schema"]!, schemas, $"{where} ({exampleKey})", wrong);
                }
            }
        }

        Assert.True(checkedAt.Count > 500, $"only {checkedAt.Count} examples; the walk is broken.");
        Assert.Contains("POST /v1/outbox/{jobNamespace}/requeue 202", checkedAt);
        Assert.Contains("POST /v1/jobs 409", checkedAt);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// Every instant an example carries is one the server writes: UTC, so it ends in Z or an offset, and a year after
    /// 2000. A staged instant left at its default reads 0001-01-01T00:00:00, with no zone, which no stored row holds.
    /// </summary>
    [Fact]
    public async Task Every_example_instant_names_its_zone_and_a_real_year()
    {
        var instants = 0;
        var wrong = new List<string>();
        foreach (var (key, operation) in Operations(await ActaOpenApiDocument.GenerateAsync()))
        {
            var media = Members(operation["requestBody"]?["content"])
                .Concat(Members(operation["responses"]).SelectMany(response => Members(response.Value?["content"])))
                .Select(content => content.Value);
            foreach (var text in media.SelectMany(m => Members(m?["examples"])).SelectMany(example => Strings(example.Value?["value"])))
            {
                if (InstantText().Match(text) is not { Success: true } instant)
                {
                    continue;
                }
                instants++;
                if (!instant.Groups["zone"].Success || int.Parse(instant.Groups["year"].Value, CultureInfo.InvariantCulture) < 2000)
                {
                    wrong.Add($"{key}: {text}");
                }
            }
        }

        Assert.True(instants > 20, $"only {instants} instants in the examples; the walk is broken.");
        Assert.True(wrong.Count == 0, "Instants with no zone or before 2000:\n" + string.Join("\n", wrong));

        static IEnumerable<string> Strings(JsonNode? node) =>
            node switch
            {
                JsonObject members => members.SelectMany(member => Strings(member.Value)),
                JsonArray items => items.SelectMany(Strings),
                JsonValue value when value.TryGetValue<string>(out var text) => [text],
                _ => [],
            };
    }

    [GeneratedRegex(@"^(?<year>\d{4})-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(?<zone>Z|[+-]\d{2}:\d{2})?$")]
    private static partial Regex InstantText();

    /// <summary>
    /// A published request is one the real operations take, not only the staged fakes: the checks each operation runs
    /// in process before it reaches the database accept it. The calendar draft's definition compiles, the enqueue passes
    /// the enqueue's validation, the overrides pass the override checks, and the tenant and namespace fields pass theirs.
    /// </summary>
    [Fact]
    public void Each_request_example_passes_its_operation_own_checks()
    {
        static T Body<T>(string key, JsonTypeInfo<T> info) => JsonSerializer.Deserialize(OpenApiExamples.Requests[key].Trim(), info)!;
        var draft = Body("POST /calendars/{jobNamespace}/{calendarName}/drafts", ActaApiJsonContext.Default.SaveCalendarDraftRequest);
        var enqueue = Body("POST /jobs", ActaApiJsonContext.Default.EnqueueJobRequest);
        var overrides = Body(
            "PUT /definitions/{jobNamespace}/{jobName}/overrides",
            ActaApiJsonContext.Default.UpdateDefinitionOverridesRequest
        );
        var register = Body("POST /tenants", ActaApiJsonContext.Default.RegisterTenantRequest);
        var tenant = Body("PUT /tenants/{tenantName}", ActaApiJsonContext.Default.UpdateTenantRequest);
        var ns = Body("PUT /namespaces/{jobNamespace}", ActaApiJsonContext.Default.UpdateNamespaceRequest);

        IReadOnlyList<string> problems = Record.Exception(() =>
            CalendarDefinition.Compile(draft.Role, draft.Definition.GetRawText())
        ) switch
        {
            null => [],
            CalendarDefinitionException refused => refused.Problems,
            var other => [other.Message],
        };
        Action[] checks =
        [
            () =>
                JobEnqueueRequestValidation.NormalizeAndValidate(
                    new Acta.EnqueueJobRequest(
                        JobNamespace: enqueue.JobNamespace!,
                        JobName: enqueue.JobName!,
                        Input: enqueue.Input!.ToPayload("input"),
                        IdempotencyKey: enqueue.IdempotencyKey,
                        CorrelationKey: enqueue.CorrelationKey,
                        Priority: enqueue.Priority,
                        NextRunAtUtc: enqueue.NextRunAtUtc,
                        DelaySeconds: enqueue.DelaySeconds,
                        TenantName: enqueue.TenantName,
                        Lane: enqueue.Lane,
                        ConcurrencyKey: enqueue.ConcurrencyKey,
                        Tags: enqueue.Tags
                    ),
                    "request"
                ),
            () => UpdateDefinitionOverridesHandler.Normalize(overrides.Overrides!),
            () => NameSyntax.Canonicalize(register.TenantName!, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true),
            () => CatalogValidation.ValidateTenant(register.DisplayName, register.Description),
            () => CatalogValidation.ValidateTenant(tenant.DisplayName, tenant.Description),
            () => CatalogValidation.ValidateNamespace(ns.OwnerTeam, ns.Description),
        ];

        Assert.Equal(CalendarRoleCode.Availability, draft.Role);
        Assert.Empty(problems);
        Assert.All(checks, check => Assert.Null(Record.Exception(check)));
    }

    /// <summary>The operations of one document keyed as <c>METHOD /path</c>, with parameter and response refs resolved.</summary>
    private static Dictionary<string, JsonNode> Operations(string json)
    {
        var document = JsonNode.Parse(json)!;
        var operations = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var (path, item) in Members(document["paths"]))
        {
            foreach (var (method, operation) in Members(item))
            {
                var resolved = operation!.DeepClone().AsObject();
                if (resolved["parameters"] is JsonArray parameters)
                {
                    for (var i = 0; i < parameters.Count; i++)
                    {
                        if (
                            ResolveComponent(document, "parameters", parameters[i]) is { } target
                            && !ReferenceEquals(target, parameters[i])
                        )
                        {
                            parameters[i] = target.DeepClone();
                        }
                    }
                }
                if (resolved["responses"] is JsonObject responses)
                {
                    foreach (var code in responses.Select(pair => pair.Key).ToList())
                    {
                        if (
                            ResolveComponent(document, "responses", responses[code]) is { } target
                            && !ReferenceEquals(target, responses[code])
                        )
                        {
                            responses[code] = target.DeepClone();
                        }
                    }
                }
                operations[$"{method.ToUpperInvariant()} {path}"] = resolved;
            }
        }
        return operations;
    }

    private static JsonNode? ResolveComponent(JsonNode document, string section, JsonNode? entry) =>
        entry?["$ref"]?.GetValue<string>() is { } reference ? document["components"]?[section]?[reference.Split('/')[^1]] : entry;

    private static List<string> Required(JsonNode schema) => [.. Elements(schema["required"]).Select(n => n!.GetValue<string>())];

    private static Type? EnumType(string schemaName) =>
        typeof(IJobs)
            .Assembly.GetTypes()
            .Concat(typeof(ActaApiJsonContext).Assembly.GetTypes())
            .FirstOrDefault(t => t.IsEnum && string.Equals(t.Name, schemaName, StringComparison.Ordinal));

    /// <summary>Every inline schema in the document, with where it sits: components, their members, and operation parameters.</summary>
    private static List<(string Where, JsonNode Schema)> AllSchemas(JsonNode document)
    {
        var found = new List<(string, JsonNode)>();
        foreach (var (name, schema) in Members(document["components"]?["schemas"]))
        {
            Walk(schema, $"components.schemas.{name}", found);
        }
        foreach (var (name, parameter) in Members(document["components"]?["parameters"]))
        {
            Walk(parameter?["schema"], $"components.parameters.{name}", found);
        }
        foreach (var (path, item) in Members(document["paths"]))
        {
            foreach (var (method, operation) in Members(item))
            {
                foreach (var parameter in Elements(operation?["parameters"]))
                {
                    if (parameter?["$ref"] is not null)
                    {
                        continue;
                    }
                    Walk(parameter?["schema"], $"{method.ToUpperInvariant()} {path} {parameter?["name"]}", found);
                }
            }
        }
        return found;

        static void Walk(JsonNode? schema, string where, List<(string, JsonNode)> found)
        {
            if (schema is not JsonObject node || node.ContainsKey("$ref"))
            {
                return;
            }

            found.Add((where, node));
            foreach (var (name, property) in Members(node["properties"]))
            {
                Walk(property, $"{where}.{name}", found);
            }
            Walk(node["items"], $"{where}[]", found);
            foreach (var keyword in CompositionKeywords)
            {
                foreach (var branch in Elements(node[keyword]))
                {
                    Walk(branch, where, found);
                }
            }
        }
    }

    /// <summary>One schema property, path placeholder, or operation parameter found in the document.</summary>
    private sealed record WireMember(string Name, string Where, bool IsInteger);

    // Walks one schema, naming every property it reaches; composition keywords are followed, $ref is not, because every
    // referenced component is walked in its own right.
    private static void CollectSchemaMembers(JsonNode? schema, string where, List<WireMember> members)
    {
        if (schema is not JsonObject node)
        {
            return;
        }

        foreach (var (name, property) in Members(node["properties"]))
        {
            members.Add(new WireMember(name, where, IsInteger(property)));
            CollectSchemaMembers(property, $"{where}.{name}", members);
        }

        CollectSchemaMembers(node["items"], $"{where}[]", members);
        CollectSchemaMembers(node["additionalProperties"], $"{where}{{}}", members);
        foreach (var keyword in CompositionKeywords)
        {
            foreach (var branch in Elements(node[keyword]))
            {
                CollectSchemaMembers(branch, where, members);
            }
        }
    }

    private static readonly string[] CompositionKeywords = ["allOf", "anyOf", "oneOf"];

    private static IEnumerable<KeyValuePair<string, JsonNode?>> Members(JsonNode? node) =>
        node as JsonObject ?? Enumerable.Empty<KeyValuePair<string, JsonNode?>>();

    private static IEnumerable<JsonNode?> Elements(JsonNode? node) => node as JsonArray ?? Enumerable.Empty<JsonNode?>();

    // OpenAPI 3.1 renders a nullable type as a type array, so both spellings are recognized.
    private static bool IsInteger(JsonNode? schema) => HasType(schema, "integer");

    private static bool HasType(JsonNode? schema, string type) =>
        schema?["type"] switch
        {
            JsonArray types => types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var text) && text == type),
            JsonValue single => single.TryGetValue<string>(out var text) && text == type,
            _ => false,
        };

    private static IEnumerable<string> PathPlaceholders(string path)
    {
        var start = path.IndexOf('{', StringComparison.Ordinal);
        while (start >= 0)
        {
            var end = path.IndexOf('}', start);
            if (end < 0)
            {
                yield break;
            }
            yield return path[(start + 1)..end];
            start = path.IndexOf('{', end);
        }
    }

    // The file's line endings normalize on both sides so the committed document matches on every platform.
    private static string Normalize(string json) => json.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();

    /// <summary>First differing line, so a failure names the drift instead of only announcing it.</summary>
    private static string FirstDifference(string committed, string generated)
    {
        var left = committed.Split('\n');
        var right = generated.Split('\n');
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var a = i < left.Length ? left[i].Trim() : "(end of file)";
            var b = i < right.Length ? right[i].Trim() : "(end of file)";
            if (!string.Equals(a, b, StringComparison.Ordinal))
            {
                return $"line {i + 1}. committed: {a} | generated: {b}.";
            }
        }
        return "no single line differs.";
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Acta.slnx")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Could not locate Acta.slnx from " + AppContext.BaseDirectory);
    }
}

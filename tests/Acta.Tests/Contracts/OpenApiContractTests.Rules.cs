using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Acta.Tests.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Contracts;

public sealed partial class OpenApiContractTests
{
    /// <summary>
    /// One request member's rule as its route holds it: the body with the member set to each JSON value in turn —
    /// <see cref="Taken"/> / <see cref="Refused"/> where both the route and the portable RE2 schema agree,
    /// <see cref="ServerTaken"/> where the route leniently normalizes input (e.g. outer whitespace) beyond the canonical pattern,
    /// and <see cref="ServerRefused"/> where the route enforces rules beyond portable RE2 JSON Schema (e.g. <c>sys.</c> reservation
    /// or C1 control characters).
    /// </summary>
    private sealed record RuleProof(string Schema, string Member, HttpMethod Method, string Path, Func<string, string> Body)
    {
        public string[] Taken { get; init; } = [];

        public string[] Refused { get; init; } = [];

        public string[] ServerTaken { get; init; } = [];

        public string[] ServerRefused { get; init; } = [];
    }

    private static string Text(int length, char fill = 'a') => $"\"{new string(fill, length)}\"";

    private static string Enqueue(string member, string value) =>
        $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":"echo",{{member}}}""".Replace("{v}", value, StringComparison.Ordinal);

    private static string Overrides(string member, string value)
    {
        var overrides = JsonNode.Parse(NoOverrides)!.AsObject();
        overrides[member] = JsonNode.Parse(value);
        return $$"""{"overrides":{{overrides.ToJsonString()}},"expectedVersion":0}""";
    }

    private static string Upsert(string member, string value) =>
        $$"""{"expression":"0 9 * * *",{{member}}}""".Replace("{v}", value, StringComparison.Ordinal);

    private static string Tags(int count) =>
        "[" + string.Join(",", Enumerable.Range(0, count).Select(i => $$"""{"name":"tag-{{i}}"}""")) + "]";

    /// <summary>Each request member rule's proof, over the SQLite host's openapi-probe namespace and its tenant acme.</summary>
    private static readonly RuleProof[] RuleProofs =
    [
        new("EnqueueJobRequest", "jobNamespace", HttpMethod.Post, "jobs", v => $$"""{"jobNamespace":{{v}},"jobName":"echo"}""")
        {
            Taken = ["\"Openapi-Probe\""],
            Refused = ["\"bad key\"", Text(65)],
            ServerTaken = ["\" Openapi-Probe \""],
            ServerRefused = ["\"sys\""],
        },
        new("EnqueueJobRequest", "jobName", HttpMethod.Post, "jobs", v => $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":{{v}}}""")
        {
            Taken = ["\"ECHO\""],
            Refused = ["\"bad key\"", Text(129)],
            ServerRefused = ["\"sys.retention\""],
        },
        new("EnqueueJobRequest", "idempotencyKey", HttpMethod.Post, "jobs", v => Enqueue("\"idempotencyKey\":{v}", v))
        {
            Taken = ["\"Order#42\"", "\" Order#42 \"", "\"Ana Novak \\u6ce8\\u6587\"", Text(128), Text(128, '\u6ce8')],
            Refused = [Text(129)],
            ServerTaken = [$"\" {new string('a', 128)} \""],
            ServerRefused = ["\"sys.x\"", "\" sys.x\"", "\"   \"", "\"nul\\u0000key\""],
        },
        new("EnqueueJobRequest", "correlationKey", HttpMethod.Post, "jobs", v => Enqueue("\"correlationKey\":{v}", v))
        {
            Taken = [Text(128), "\"trace 42 \\u6ce8\\u6587\""],
            Refused = [Text(129)],
            ServerRefused = ["\"nul\\u0000key\""],
        },
        new("EnqueueJobRequest", "tenantName", HttpMethod.Post, "jobs", v => Enqueue("\"tenantName\":{v}", v))
        {
            Taken = ["\"ACME\""],
            Refused = ["\"bad key\""],
            ServerTaken = ["\" ACME \""],
            ServerRefused = ["\"sys\""],
        },
        new("EnqueueJobRequest", "delaySeconds", HttpMethod.Post, "jobs", v => Enqueue("\"delaySeconds\":{v}", v))
        {
            Taken = ["0"],
            Refused = ["-1"],
        },
        new("EnqueueJobRequest", "lane", HttpMethod.Post, "jobs", v => Enqueue("\"lane\":{v}", v))
        {
            Taken = ["\"Reports\""],
            Refused = ["\"bad key\""],
            ServerRefused = ["\"sys.lane\""],
        },
        new("EnqueueJobRequest", "concurrencyKey", HttpMethod.Post, "jobs", v => Enqueue("\"concurrencyKey\":{v}", v))
        {
            Taken = [Text(128), "\"customer \\u6ce8\\u6587\""],
            Refused = [Text(129)],
            ServerRefused = ["\"nul\\u0000key\""],
        },
        new("EnqueueJobRequest", "tags", HttpMethod.Post, "jobs", v => Enqueue("\"tags\":{v}", v))
        {
            Taken = [Tags(32)],
            Refused = [Tags(33)],
        },
        new("TagInput", "name", HttpMethod.Post, "jobs", v => Enqueue("\"tags\":[{\"name\":{v}}]", v))
        {
            Taken = ["\"Env\""],
            Refused = ["\"bad key\""],
            ServerTaken = ["\" Env \""],
            ServerRefused = ["\"sys.env\""],
        },
        new("TagInput", "value", HttpMethod.Post, "jobs", v => Enqueue("\"tags\":[{\"name\":\"env\",\"value\":{v}}]", v))
        {
            Taken = [Text(128), "\"EU West\""],
            Refused = [Text(129), "\"EU\\u0001West\""],
        },
        new("UpsertTagRequest", "value", HttpMethod.Put, "tenants/acme/tags/env", v => $$"""{"value":{{v}}}""")
        {
            Taken = [Text(128)],
            Refused = [Text(129), "\"EU\\u0001West\""],
            ServerRefused = ["\"EU\\u0085West\""],
        },
        new("RegisterTenantRequest", "tenantName", HttpMethod.Post, "tenants", v => $$"""{"tenantName":{{v}}}""")
        {
            Taken = ["\"Globex\""],
            Refused = ["\"bad key\"", Text(129)],
            ServerTaken = ["\" Globex \""],
            ServerRefused = ["\"sys\""],
        },
        new("RegisterTenantRequest", "displayName", HttpMethod.Post, "tenants", v => $$"""{"tenantName":"initech","displayName":{{v}}}""")
        {
            Taken = [Text(128)],
            Refused = [Text(129)],
        },
        new("RegisterTenantRequest", "description", HttpMethod.Post, "tenants", v => $$"""{"tenantName":"initech","description":{{v}}}""")
        {
            Taken = [Text(512)],
            Refused = [Text(513)],
        },
        new("UpdateTenantRequest", "displayName", HttpMethod.Put, "tenants/acme", v => $$"""{"displayName":{{v}},"expectedVersion":0}""")
        {
            Taken = [Text(128)],
            Refused = [Text(129)],
        },
        new("UpdateTenantRequest", "description", HttpMethod.Put, "tenants/acme", v => $$"""{"description":{{v}},"expectedVersion":0}""")
        {
            Taken = [Text(512)],
            Refused = [Text(513)],
        },
        new("UpdateNamespaceRequest", "ownerTeam", HttpMethod.Put, $"namespaces/{SqliteNamespace}", v =>
            $$"""{"ownerTeam":{{v}},"expectedVersion":0}"""
        )
        {
            Taken = [Text(512)],
            Refused = [Text(513)],
        },
        new("UpdateNamespaceRequest", "description", HttpMethod.Put, $"namespaces/{SqliteNamespace}", v =>
            $$"""{"description":{{v}},"expectedVersion":0}"""
        )
        {
            Taken = [Text(512)],
            Refused = [Text(513)],
        },
        .. OverrideProofs(
            ("maxAttempts", ["1", "32767"], ["0", "32768"]),
            ("concurrencyLimit", ["1", "1024"], ["0", "1025"]),
            ("backoff", ["\"1s..2s\""], [Text(65)]),
            ("executionTimeoutSeconds", ["1", "2147483"], ["0", "2147484"]),
            ("deadlineSeconds", ["0"], ["-1"]),
            ("retentionSeconds", ["0"], ["-1"]),
            ("runbookUrl", [$"\"https://example.com/{new string('a', 492)}\""], [Text(513), "\"https://example.com/caf\\u00E9\""])
        ),
        new("DefinitionPolicyOverrides", "alertChannelName", HttpMethod.Put, $"definitions/{SqliteNamespace}/echo/overrides", v =>
            Overrides("alertChannelName", v)
        )
        {
            Taken = ["\"Ops-Pager\""],
            Refused = ["\"bad key\"", Text(129)],
            ServerTaken = ["\" Ops-Pager \""],
        },
        new("PublishCalendarRequest", "candidateVersion", HttpMethod.Post, $"calendars/{SqliteNamespace}/daily/publish", v =>
            $$"""{"candidateVersion":{{v}}}"""
        )
        {
            Taken = ["1"],
            Refused = ["0"],
        },
        new("UpsertScheduleRequest", "expression", HttpMethod.Put, SchedulePath, v => $$"""{"expression":{{v}}}""")
        {
            Taken = ["\"0 9 * * *\"", "\"5m\""],
            Refused = [$"\"0 9 * * *{new string(' ', 119)}0\""],
            ServerTaken = [$"\"0 9 * * *{new string(' ', 120)}\""],
            ServerRefused = ["\"not a cron\"", "\"H * * * *\"", "\"H/15 * * * *\"", "\"0 H * * *\"", "\"H * * * * *\""],
        },
        new("UpsertScheduleRequest", "calendar", HttpMethod.Put, SchedulePath, v => $$"""{"calendar":{{v}}}""")
        {
            Taken = ["\"Office-Hours\""],
            Refused = ["\"bad key\"", Text(129), "\"\""],
            ServerTaken = ["\" Office-Hours \""],
            ServerRefused = ["\"sys\""],
        },
        new("UpsertScheduleRequest", "timeZoneId", HttpMethod.Put, SchedulePath, v => Upsert("\"timeZoneId\":{v}", v))
        {
            Taken = ["\"UTC\"", "\"Europe/Ljubljana\"", "\"America/New_York\"", "\"\""],
            Refused = [Text(129)],
            ServerRefused = ["\"Nowhere/Land\"", "\"Central European Standard Time\"", "\"localtime\""],
        },
        new("UpsertScheduleRequest", "maxOutstanding", HttpMethod.Put, SchedulePath, v => Upsert("\"maxOutstanding\":{v}", v))
        {
            Taken = ["1"],
            Refused = ["0"],
        },
        new("UpsertScheduleRequest", "expireAfterSeconds", HttpMethod.Put, SchedulePath, v =>
            Upsert("\"expireAction\":\"continue\",\"expireAfterSeconds\":{v}", v)
        )
        {
            Taken = ["1", "2147483647"],
            Refused = ["0", "-1"],
        },
        new("UpsertScheduleRequest", "availability", HttpMethod.Put, SchedulePath, v => Upsert("\"availability\":{v}", v))
        {
            Taken = ["\"Office-Hours\""],
            Refused = ["\"bad key\"", Text(129)],
            ServerTaken = ["\" Office-Hours \"", "\"\""],
            ServerRefused = ["\"sys\""],
        },
        new("UpsertScheduleRequest", "description", HttpMethod.Put, SchedulePath, v => Upsert("\"description\":{v}", v))
        {
            Taken = [Text(512)],
            Refused = [Text(513)],
        },
        new("UpsertScheduleRequest", "tenantName", HttpMethod.Put, SchedulePath, v => Upsert("\"tenantName\":{v}", v))
        {
            Taken = ["\"ACME\""],
            Refused = ["\"bad key\"", Text(129)],
            ServerTaken = ["\" ACME \""],
            ServerRefused = ["\"sys\""],
        },
        new("EnqueueJobsRequest", "jobs", HttpMethod.Post, "jobs/batch", v => $$"""{"jobs":{{v}}}""")
        {
            Taken = ["""[{"jobNamespace":"openapi-rules","jobName":"echo"}]"""],
            Refused =
            [
                "[]",
                "["
                    + string.Join(
                        ',',
                        Enumerable.Repeat("""{"jobNamespace":"openapi-rules","jobName":"echo"}""", EnqueueJobsHandler.MaxRows + 1)
                    )
                    + "]",
            ],
        },
    ];

    private const string SchedulePath = $"schedules/{SqliteNamespace}/echo/openapi-rules";

    private static IEnumerable<RuleProof> OverrideProofs(params (string Member, string[] Taken, string[] Refused)[] members) =>
        members.Select(member => new RuleProof(
            "DefinitionPolicyOverrides",
            member.Member,
            HttpMethod.Put,
            $"definitions/{SqliteNamespace}/echo/overrides",
            v => Overrides(member.Member, v)
        )
        {
            Taken = member.Taken,
            Refused = member.Refused,
        });

    /// <summary>
    /// Each request member rule is in the document as stated and is one its route holds: the schema carries the rule's
    /// keywords, every rule has a proof, and on the real operations each value the proof says the route takes answers
    /// anything but a 400 while each it refuses answers the 400, the member's schema agreeing on every one.
    /// </summary>
    [Fact]
    public async Task Each_request_rule_is_one_its_route_holds()
    {
        var schemas = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!["components"]!["schemas"]!.AsObject();
        var wrong = new List<string>();
        foreach (var rule in ActaOpenApiDocument.RequestMemberRules)
        {
            var member = schemas[rule.Schema]?["properties"]?[rule.Member];
            (string Keyword, string? Expected)[] keywords =
            [
                ("minimum", rule.Minimum?.ToString(CultureInfo.InvariantCulture)),
                ("maximum", rule.Maximum?.ToString(CultureInfo.InvariantCulture)),
                ("maxLength", rule.MaxLength?.ToString(CultureInfo.InvariantCulture)),
                ("minItems", rule.MinItems?.ToString(CultureInfo.InvariantCulture)),
                ("maxItems", rule.MaxItems?.ToString(CultureInfo.InvariantCulture)),
                ("pattern", rule.Pattern),
            ];
            foreach (var (keyword, expected) in keywords)
            {
                var stated = member?[keyword] is JsonValue value ? value.ToString() : null;
                if (stated != expected)
                {
                    wrong.Add($"{rule.Schema}.{rule.Member}: {keyword} is {stated ?? "absent"}, not {expected ?? "absent"}.");
                }
            }
        }
        Assert.Equal(
            ActaOpenApiDocument.RequestMemberRules.Select(rule => $"{rule.Schema}.{rule.Member}").Order(StringComparer.Ordinal),
            RuleProofs.Select(proof => $"{proof.Schema}.{proof.Member}").Order(StringComparer.Ordinal)
        );

        await WithSqliteHostAsync(async client =>
        {
            await SendControlAsync(client, HttpMethod.Post, "tenants", """{"tenantName":"acme"}""");
            foreach (var proof in RuleProofs)
            {
                var schema = schemas[proof.Schema]!["properties"]![proof.Member]!;
                foreach (
                    var (value, routeTakes, schemaAllows) in proof
                        .Taken.Select(v => (v, true, true))
                        .Concat(proof.Refused.Select(v => (v, false, false)))
                        .Concat(proof.ServerTaken.Select(v => (v, true, false)))
                        .Concat(proof.ServerRefused.Select(v => (v, false, true)))
                )
                {
                    var answered = await SendControlAsync(client, proof.Method, proof.Path, proof.Body(value));
                    var allowed = Breaks(JsonNode.Parse(value), schema, schemas, "value").Count == 0;
                    if ((answered != HttpStatusCode.BadRequest) != routeTakes || allowed != schemaAllows)
                    {
                        wrong.Add(
                            $"{proof.Schema}.{proof.Member} = {value[..Math.Min(value.Length, 40)]}: answered {(int)answered}, the schema "
                                + $"{(allowed ? "takes" : "refuses")} it (expected {(schemaAllows ? "takes" : "refuses")}), and the route "
                                + $"expected {(routeTakes ? "takes" : "refuses")}."
                        );
                    }
                }
            }
        });

        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// Every operation that takes a reason, in its body or its query, states the server's cap on it, and answers a reason
    /// one character past that cap with the 400 that says so and one at the cap with anything but a 400.
    /// </summary>
    [Fact]
    public async Task Every_reason_states_the_cap_its_route_holds_it_to()
    {
        const string member = "reasonMessage";
        var json = await ActaOpenApiDocument.GenerateAsync();
        var schemas = JsonNode.Parse(json)!["components"]!["schemas"]!;
        var ct = TestContext.Current.CancellationToken;
        var (app, client) = await TestDashboardHost.StartAsync(o => o.EnableControls = true, fakes: StagedFakes.Create());
        await using var _ = app;
        var checkedOperations = 0;
        var wrong = new List<string>();
        foreach (var (key, operation) in Operations(json))
        {
            var body = operation["requestBody"]?["content"]?["application/json"];
            var inBody = schemas[body?["schema"]?["$ref"]?.GetValue<string>().Split('/')[^1] ?? ""]?["properties"]?[member];
            var inQuery = Elements(operation["parameters"]).FirstOrDefault(p => p?["name"]?.GetValue<string>() == member)?["schema"];
            if ((inBody ?? inQuery) is not { } schema)
            {
                continue;
            }

            checkedOperations++;
            if (schema["maxLength"]?.GetValue<int>() != 512)
            {
                wrong.Add($"{key}: states maxLength {schema["maxLength"]?.ToString() ?? "none"}, not 512.");
            }
            foreach (var length in new[] { 512, 513 })
            {
                var reason = new string('a', length);
                HttpResponseMessage response;
                if (inBody is not null)
                {
                    var sent = body!["examples"]!.AsObject().First().Value!["value"]!.DeepClone();
                    sent[member] = reason;
                    response = await SendOperationAsync(
                        client,
                        key,
                        operation,
                        new StringContent(sent.ToJsonString(), Encoding.UTF8, "application/json")
                    );
                }
                else
                {
                    var space = key.IndexOf(' ', StringComparison.Ordinal);
                    using var request = new HttpRequestMessage(
                        new HttpMethod(key[..space]),
                        $"/acta/api{ReadUrl(key[(space + 1)..], operation)}?{member}={reason}"
                    );
                    request.Headers.Add("X-Acta-Control", "true");
                    response = await client.SendAsync(request, ct);
                }
                using (response)
                {
                    var tooLong = (await response.Content.ReadAsStringAsync(ct)).Contains(
                        "Reason message too long.",
                        StringComparison.Ordinal
                    );
                    if (tooLong != (length == 513) || (response.StatusCode == HttpStatusCode.BadRequest) != tooLong)
                    {
                        wrong.Add($"{key}: answered {(int)response.StatusCode} to a reason of {length} characters.");
                    }
                }
            }
        }

        Assert.True(checkedOperations > 20, $"only {checkedOperations} operations take a reason; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// Every error an operation documents with a body carries one example, the body the host answered the request that
    /// provoked it: a problem document whose status is the response's, with a title and an RFC 9110 type, where the
    /// response is a problem, and a control's response with its action otherwise. A 401 documents no body and so no
    /// example; a 403 names the permission the operation's x-acta-permission names, and the refused enqueue its reasonCode.
    /// </summary>
    [Fact]
    public async Task Every_documented_error_carries_the_body_the_server_answered()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var wrong = new List<string>();
        var examples = 0;
        foreach (var (key, operation) in operations)
        {
            foreach (var (status, response) in Members(operation["responses"]).Where(response => response.Key[0] is '4' or '5'))
            {
                if (response?["content"] is not JsonObject { Count: 1 } content)
                {
                    if (status != "401" || response?["content"] is not null)
                    {
                        wrong.Add($"{key} {status}: documents {response?["content"]?.AsObject().Count ?? 0} bodies.");
                    }
                    continue;
                }

                var (mediaType, media) = content.Single();
                if (media?["examples"] is not JsonObject { Count: >= 1 } named)
                {
                    wrong.Add($"{key} {status}: carries no example.");
                    continue;
                }

                examples++;
                var problem = mediaType == "application/problem+json";
                foreach (var (exKey, exObj) in named)
                {
                    var body = exObj!["value"]!;
                    var fine = problem
                        ? body["status"]?.GetValue<int>().ToString(CultureInfo.InvariantCulture) == status
                            && body["title"] is not null
                            && body["type"]?.GetValue<string>().StartsWith("https://tools.ietf.org/html/rfc9110#", StringComparison.Ordinal)
                                == true
                            && (
                                status != "403"
                                || body["detail"]
                                    ?.GetValue<string>()
                                    .Contains(
                                        operation[ActaOpenApiDocument.PermissionExtension]!.GetValue<string>(),
                                        StringComparison.Ordinal
                                    ) == true
                            )
                        : body["action"] is not null;
                    if (!fine)
                    {
                        wrong.Add($"{key} {status} ({exKey}): {body.ToJsonString()}");
                    }
                }
            }
        }

        var refusedExamples = operations["POST /v1/jobs"]["responses"]!["409"]!["content"]!["application/problem+json"]![
            "examples"
        ]!.AsObject();
        Assert.Contains(refusedExamples.Select(e => e.Value!["value"]!["reasonCode"]?.GetValue<string>()), code =>
            code == ActaOpenApiDocument.ReasonCode(EnqueueRejectionReason.NamespaceSuspended)
        );
        Assert.True(examples > 400, $"only {examples} error examples; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The document names the repository's license by its SPDX identifier, names the issue tracker as its contact,
    /// links externalDocs to the operator guide, and declares optional bearer authentication so code generators emit
    /// auth plumbing while hosts remain free to configure their own scheme.
    /// </summary>
    [Fact]
    public async Task The_document_names_its_license_and_leaves_authentication_to_the_host()
    {
        var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;
        var info = document["info"]!;
        var license = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "LICENSE"), TestContext.Current.CancellationToken);

        Assert.Equal(ActaOpenApiDocument.LicenseIdentifier, info["license"]!["identifier"]!.GetValue<string>());
        Assert.Null(info["license"]!["url"]);
        Assert.Contains("Apache License", license, StringComparison.Ordinal);
        Assert.Contains("Version 2.0", license, StringComparison.Ordinal);
        Assert.Equal("Acta", info["contact"]!["name"]!.GetValue<string>());
        Assert.Equal(ActaOpenApiDocument.ContactUrl, info["contact"]!["url"]!.GetValue<string>());
        Assert.Null(info["contact"]!["email"]);
        Assert.Equal(ActaOpenApiDocument.ExternalDocsUrl, document["externalDocs"]!["url"]!.GetValue<string>());
        var bearer = document["components"]!["securitySchemes"]![ActaOpenApiDocument.BearerSecurityScheme]!;
        Assert.Equal("http", bearer["type"]!.GetValue<string>());
        Assert.Equal("bearer", bearer["scheme"]!.GetValue<string>());
        var security = document["security"]!.AsArray();
        Assert.Contains(security, req => req is JsonObject { Count: 0 });
        Assert.Contains(security, req => req is JsonObject obj && obj.ContainsKey(ActaOpenApiDocument.BearerSecurityScheme));
        Assert.Contains(
            "The document declares optional HTTP bearer authentication (bearerAuth)",
            info["description"]!.GetValue<string>(),
            StringComparison.Ordinal
        );
    }
}

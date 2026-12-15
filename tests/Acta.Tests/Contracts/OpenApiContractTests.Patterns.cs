using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Acta.Tests.Contracts;

public sealed partial class OpenApiContractTests
{
    /// <summary>One pattern of the document, the server parser it states, and the values it is tried on.</summary>
    private sealed record PatternCase(string Name, string Pattern, int? MaxLength, Func<string, bool> Parser, string[] Seeds)
    {
        /// <summary>A value the portable RE2 schema accepts and the server refuses (e.g. reserved <c>sys.</c> names or UTF-16 length).</summary>
        public Func<string, bool> Looser { get; init; } = _ => false;

        /// <summary>A value the server leniently normalizes (e.g. outer whitespace or Kelvin U+212A) while portable RE2 patterns describe canonical spellings.</summary>
        public Func<string, bool> Stricter { get; init; } = _ => false;
    }

    private static bool IsLenientlyNormalizedName(string value) =>
        value.Length > 0 && (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Contains('\u212A'));

    private static bool IsReservedSystemValue(string value) =>
        string.Equals(value, NameSyntax.ReservedSystemName, StringComparison.OrdinalIgnoreCase)
        || value.StartsWith(NameSyntax.SystemPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Each pattern accepts what its server parser accepts and nothing else: the job, alert, and worker refs, the
    /// name every path key is, each query name filter run through the query binding and the validator its list calls, and
    /// each request member's rule run against the validator its route calls. Each is tried on its seeds and on every seed with a
    /// probe character inserted or substituted at its start, middle, and end: all of ASCII, all white space and control
    /// characters, every character whose case maps into ASCII, and a few lookalikes. A schema may take more than the server
    /// only where JSON Schema cannot say the rule: a length the server counts in UTF-16 units.
    /// </summary>
    [Fact]
    public void Each_pattern_accepts_exactly_what_its_parser_accepts()
    {
        var job = FakeJobs.FoundJobRef.ToString();
        var astral = char.ConvertFromUtf32(0x1F600);
        PatternCase[] cases =
        [
            new(
                "job ref",
                ActaOpenApiDocument.JobRefPattern,
                null,
                value => JobRef.TryParse(value, out _),
                [
                    job,
                    "job_" + job[4..].ToUpperInvariant(),
                    job + "@eu",
                    job + "@abcdefgh",
                    job + "@a1",
                    job + "@eu-west-1",
                    job + "@abcdefgh-ijklmn1",
                ]
            ),
            new(
                "alert ref",
                ActaOpenApiDocument.AlertRefPattern,
                null,
                value => AlertRef.TryParse(value, out _),
                [FakeAlerts.KnownAlertRef.ToString(), FakeAlerts.KnownAlertRef + "@eu"]
            ),
            new(
                "worker ref",
                ActaOpenApiDocument.WorkerRefPattern,
                null,
                value => WorkerRef.TryParse(value, out _),
                [FakeWorkers.KnownWorkerRef.ToString(), FakeWorkers.KnownWorkerRef + "@eu"]
            ),
            // Every path key is a name some route canonicalizes, each with its own cap and reservation, so the path pattern
            // is the name rule with neither.
            new(
                "path name",
                ActaOpenApiDocument.NamePattern(),
                null,
                value => Takes(() => NameSyntax.Canonicalize(value, "name", int.MaxValue)),
                ["billing", "billing.send-invoice", "a1-b", "sys", new string('a', 200)]
            )
            {
                Stricter = IsLenientlyNormalizedName,
            },
            new(
                "path data name",
                ActaOpenApiDocument.DataNamePattern(),
                null,
                value => Takes(() => NameSyntax.CanonicalizeDataName(value, "name", int.MaxValue)),
                ["billing", "billing.send-invoice", "customer_42", "charge.1042", "1042", "item.0", "sys", new string('a', 200)]
            )
            {
                Stricter = IsLenientlyNormalizedName,
            },
            new(
                "checkpoint kind",
                ActaOpenApiDocument.PathPattern("checkpointKind"),
                null,
                value => Takes(() => RouteKeys.CheckpointKind(value)),
                // Every code of the family, written out: firing, reset and unspecified are codes no value is served under.
                ["variable", "signal", "timer", "progress", "child", "firing", "reset", "unspecified"]
            ),
            new(
                "checkpoint name",
                ActaOpenApiDocument.PathPattern("checkpointName"),
                null,
                value => Takes(() => RouteKeys.CheckpointName(value)),
                [
                    "approval",
                    "sys.child.019826f0000070008000000000000007",
                    "audit.job_019a4f",
                    "-a.",
                    new string('a', 127),
                    new string('a', 128),
                ]
            ),
            .. QueryCases(),
            .. ActaOpenApiDocument.RequestMemberRules.Where(rule => rule.Pattern is not null).Select(rule => MemberCase(rule, astral)),
        ];

        var stricter = new List<string>();
        var looser = new List<string>();
        var tried = 0;
        foreach (var @case in cases)
        {
            foreach (var value in Spread(@case.Seeds).Distinct(StringComparer.Ordinal))
            {
                tried++;
                var schema =
                    PatternMatches(@case.Pattern, value) && (@case.MaxLength is not { } max || value.EnumerateRunes().Count() <= max);
                var server = @case.Parser(value);
                if (server && !schema && !@case.Stricter(value))
                {
                    stricter.Add($"{@case.Name}: the schema refuses {Escaped(value)}, which the server takes.");
                }
                else if (schema && !server && !@case.Looser(value))
                {
                    looser.Add($"{@case.Name}: the schema takes {Escaped(value)}, which the server refuses.");
                }
            }
        }

        Assert.True(tried > 50_000, $"only {tried} values tried; the spread is broken.");
        Assert.True(stricter.Count == 0, string.Join("\n", stricter.Take(40)));
        Assert.True(looser.Count == 0, string.Join("\n", looser.Take(40)));
    }

    // Each query name filter's case: the binding, which reads an empty value as an omitted one, then the validator its list
    // calls, on blank values and values around each cap.
    private static IEnumerable<PatternCase> QueryCases()
    {
        string[] seeds =
        [
            "",
            " ",
            "billing",
            "Billing.Send-Invoice",
            "customer_42",
            "1042",
            "charge.1042",
            "sys.retention",
            new string('a', NameSyntax.DefaultMaxLength),
            new string('a', NameSyntax.DefaultMaxLength + 1),
            new string('a', NameSyntax.ExtendedMaxLength),
            new string('a', NameSyntax.ExtendedMaxLength + 1),
            FakeJobs.FoundJobRef.ToString(),
            FakeJobs.FoundJobRef + "@eu",
            FakeWorkers.KnownWorkerRef.ToString(),
            FakeWorkers.KnownWorkerRef + "@eu",
        ];
        (string Route, string Parameter, bool Required, Action<string?> Validate)[] filters =
        [
            ("v1/jobs", "jobNamespace", false, value => QueryValidation.ValidateNamespace(value, "jobNamespace")),
            ("v1/jobs/by-idempotency-key", "jobNamespace", true, value =>
                JobLookup.ByIdempotencyKey(value ?? throw new InvalidQueryException("jobNamespace is required."), "ck-1")
            ),
            ("v1/jobs", "jobName", false, value => QueryValidation.ValidateJobName(value, "billing", "jobName")),
            ("v1/jobs", "tenantName", false, value => QueryValidation.ValidateExtendedName(value, "tenantName")),
            ("v1/jobs", "lane", false, value => QueryValidation.ValidateExtendedName(value, "lane")),
            ("v1/namespaces", "nameContains", false, value =>
                QueryValidation.ValidateNameFragment(value, "nameContains", NameSyntax.DefaultMaxLength)
            ),
            ("v1/definitions", "nameContains", false, value =>
                QueryValidation.ValidateNameFragment(value, "nameContains", NameSyntax.ExtendedMaxLength)
            ),
            ("v1/jobs", "parentJobRef", false, value => RequireRef(value, text => JobRef.TryParse(text, out _))),
            ("v1/events", "jobRef", false, value => RequireRef(value, text => JobRef.TryParse(text, out _))),
            ("v1/alerts", "jobRef", false, value => RequireRef(value, text => JobRef.TryParse(text, out _))),
            ("v1/events", "workerRef", false, value => RequireRef(value, text => WorkerRef.TryParse(text, out _))),
        ];
        return filters.Select(filter => new PatternCase(
            $"{filter.Route}?{filter.Parameter}",
            ActaOpenApiDocument.QueryPattern(filter.Parameter, filter.Route, filter.Required)!,
            ActaOpenApiDocument.QueryMaxLength(filter.Parameter, filter.Route),
            value =>
                Takes(() =>
                    filter.Validate(
                        QueryReader.Bind(
                            new DefaultHttpContext
                            {
                                Request = { Query = new QueryCollection(new Dictionary<string, StringValues> { ["filter"] = value }) },
                            }.Request,
                            static query => query.Text("filter")
                        )
                    )
                ),
            seeds
        )
        {
            Stricter = IsLenientlyNormalizedName,
        });

        static void RequireRef(string? value, Func<string, bool> parses)
        {
            if (value is not null && !parses(value))
            {
                throw new InvalidQueryException("not a valid ref.");
            }
        }
    }

    // A request member's pattern case: its rule against the validator its route calls, on values around its length cap.
    private static PatternCase MemberCase(ActaOpenApiDocument.MemberRule rule, string astral)
    {
        Func<string, bool> parser = (rule.Schema, rule.Member) switch
        {
            ("EnqueueJobRequest", "jobNamespace") => value => Enqueues(request => request with { JobNamespace = value }),
            ("EnqueueJobRequest", "jobName") => value => Enqueues(request => request with { JobName = value }),
            ("EnqueueJobRequest", "tenantName") => value => Enqueues(request => request with { TenantName = value }),
            ("EnqueueJobRequest", "lane") => value => Enqueues(request => request with { Lane = value }),
            ("TagInput", "name") => value => Takes(() => TagInput.Normalize(new TagInput(value), "tag")),
            ("TagInput" or "UpsertTagRequest", "value") => value => Takes(() => TagInput.Normalize(new TagInput("env", value), "tag")),
            ("RegisterTenantRequest", "tenantName") => value =>
                Takes(() => NameSyntax.CanonicalizeDataName(value, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true)),
            ("UpsertScheduleRequest", "calendar" or "availability") => value =>
                Takes(() => NameSyntax.Canonicalize(value, rule.Member, NameSyntax.ExtendedMaxLength, reserveSystem: true)),
            ("UpsertScheduleRequest", "tenantName") => value =>
                Takes(() => NameSyntax.CanonicalizeDataName(value, rule.Member, NameSyntax.ExtendedMaxLength, reserveSystem: true)),
            ("DefinitionPolicyOverrides", "alertChannelName") => value =>
                Takes(() => UpdateDefinitionOverridesHandler.Normalize(new DefinitionPolicyOverrides(AlertChannelName: value))),
            ("DefinitionPolicyOverrides", "runbookUrl") => value =>
                Takes(() => UpdateDefinitionOverridesHandler.Normalize(new DefinitionPolicyOverrides(RunbookUrl: value))),
            _ => throw new InvalidOperationException(
                $"{rule.Schema}.{rule.Member} has a pattern and no parser here: name the validator its route calls."
            ),
        };
        var cap = rule.MaxLength ?? MaxLengthIn(rule.Pattern!) ?? 128;
        string[] seeds =
        [
            "billing",
            "Billing.Send-Invoice",
            "customer_42",
            "charge.1042",
            "1042",
            "sys",
            "sys.retention",
            "auth0|123",
            "EU West",
            "https://example.com/runbook",
            new string('a', cap),
            new string('a', cap + 1),
            new string('a', cap - 1) + astral,
        ];
        return new PatternCase($"{rule.Schema}.{rule.Member}", rule.Pattern!, rule.MaxLength, parser, seeds)
        {
            Looser = value =>
                (rule.MaxLength is { } max && value.Length > max && value.EnumerateRunes().Count() <= max)
                || (rule.ReservesSystem && IsReservedSystemValue(value))
                || (rule.Pattern == ActaOpenApiDocument.DisplayValuePattern && value.Any(c => c is >= '\u0080' and <= '\u009F')),
            Stricter =
                rule.Pattern == ActaOpenApiDocument.NamePattern() || rule.Pattern == ActaOpenApiDocument.DataNamePattern()
                    ? IsLenientlyNormalizedName
                    : _ => false,
        };
    }

    // The length cap a pattern's lookahead or key run states, such as {1,64}.
    private static int? MaxLengthIn(string pattern) =>
        System.Text.RegularExpressions.Regex.Match(pattern, @"\{1,(?<max>\d+)\}") is { Success: true } match
            ? int.Parse(match.Groups["max"].Value, System.Globalization.CultureInfo.InvariantCulture)
            : null;

    private static bool Enqueues(Func<Acta.EnqueueJobRequest, Acta.EnqueueJobRequest> with) =>
        Takes(() =>
            JobEnqueueRequestValidation.NormalizeAndValidate(with(new Acta.EnqueueJobRequest("billing", "send-invoice")), "request")
        );

    private static bool Takes(Action parse)
    {
        try
        {
            parse();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidQueryException or MalformedRouteKeyException)
        {
            return false;
        }
    }

    // Each seed, and each with every probe inserted at, or put in place of the character at, its start, middle, and end.
    private static IEnumerable<string> Spread(IEnumerable<string> seeds)
    {
        foreach (var seed in seeds)
        {
            yield return seed;
            foreach (var at in new[] { 0, seed.Length / 2, seed.Length }.Distinct())
            {
                foreach (var probe in ProbeCharacters.Value)
                {
                    yield return seed.Insert(at, probe);
                    if (at < seed.Length)
                    {
                        yield return seed.Remove(at, 1).Insert(at, probe);
                    }
                }
            }
        }
    }

    // ASCII, white space, control characters, every character whose lowercase or uppercase is ASCII, a few lookalikes,
    // and one character outside the BMP.
    private static readonly Lazy<string[]> ProbeCharacters = new(() =>
    {
        static bool Ascii(string text) => text.All(char.IsAscii);
        var probes = new SortedSet<int>(Enumerable.Range(0, 0x80))
        {
            0x00E9,
            0x0130,
            0x0131,
            0x017F,
            0x0660,
            0x200B,
            0x212B,
            0xFEFF,
            0xFF10,
            0xFF21,
            0xFF41,
        };
        for (var code = 0x80; code <= 0xFFFF; code++)
        {
            var character = (char)code;
            if (char.IsSurrogate(character))
            {
                continue;
            }
            var text = character.ToString();
            if (
                char.IsWhiteSpace(character)
                || char.IsControl(character)
                || Ascii(text.ToLowerInvariant())
                || Ascii(text.ToUpperInvariant())
            )
            {
                probes.Add(code);
            }
        }
        return [.. probes.Select(code => ((char)code).ToString()), char.ConvertFromUtf32(0x1F600)];
    });

    private static string Escaped(string value) =>
        "\"" + string.Concat(value.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}")) + "\"";

    /// <summary>Every path parameter states its parser's pattern and an example that pattern and the parser both take.</summary>
    [Fact]
    public async Task Each_path_parameter_states_its_pattern_and_an_example_its_route_reads()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var wrong = new List<string>();
        var parameters = 0;
        foreach (var (key, operation) in operations)
        {
            foreach (var parameter in Elements(operation["parameters"]).Where(p => p?["in"]?.GetValue<string>() == "path"))
            {
                parameters++;
                var name = parameter!["name"]!.GetValue<string>();
                var pattern = parameter["schema"]?["pattern"]?.GetValue<string>() ?? "";
                var maxLength = parameter["schema"]?["maxLength"]?.GetValue<int>();
                var example = parameter["examples"]?["example"]?["value"]?.GetValue<string>() ?? "";
                if (
                    pattern != ActaOpenApiDocument.PathPattern(name)
                    || maxLength != ActaOpenApiDocument.PathMaxLength(name)
                    || !PatternMatches(pattern, example)
                    || (maxLength is { } cap && example.Length > cap)
                    || !PathParser(name)(example)
                )
                {
                    wrong.Add($"{key} {name}: pattern {pattern}, maxLength {maxLength}, example '{example}'.");
                }
            }
        }

        Assert.True(parameters > 80, $"only {parameters} path parameters; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // The parser each path key's routes call, at its most lenient.
    private static Func<string, bool> PathParser(string parameter) =>
        parameter switch
        {
            "jobRef" => value => JobRef.TryParse(value, out _),
            "alertRef" => value => AlertRef.TryParse(value, out _),
            "workerRef" => value => WorkerRef.TryParse(value, out _),
            "checkpointKind" => value => Takes(() => RouteKeys.CheckpointKind(value)),
            "checkpointName" => value => Takes(() => RouteKeys.CheckpointName(value)),
            "scheduleName" or "tenantName" or "tagName" or "signalName" => value =>
                Takes(() => NameSyntax.CanonicalizeDataName(value, parameter, int.MaxValue)),
            _ => value => Takes(() => NameSyntax.Canonicalize(value, parameter, int.MaxValue)),
        };

    /// <summary>
    /// On the real operations every spelling of a path key that reads its target is one the key's pattern takes: each
    /// read, over targets the SQLite host holds, is sent the stored key and its other spellings, a name in capitals,
    /// padded with white space, or with a stray dot or hyphen at an end, a ref with its prefix or its hex in capitals or
    /// padded, and each spelling answered as the stored key is must match the pattern. A route may refuse a spelling its
    /// pattern takes. A key no pattern takes is the 400 on every route that declares one, the controls included, and a
    /// miss on a route that declares none.
    /// </summary>
    [Fact]
    public async Task Every_spelling_a_route_reads_its_target_by_matches_the_key_pattern()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var wrong = new List<string>();
        var compared = 0;
        await WithSqliteHostAsync(async client =>
        {
            var ct = TestContext.Current.CancellationToken;
            await SendControlAsync(client, HttpMethod.Post, "tenants", """{"tenantName":"acme"}""");
            await SendControlAsync(
                client,
                HttpMethod.Post,
                $"calendars/{SqliteNamespace}/daily/drafts",
                """{"role":"occurrence","definition":{"kind":"daily-local-time","timeZone":"UTC","times":["09:00"]}}"""
            );
            using var enqueued = await SendControlRequestAsync(
                client,
                HttpMethod.Post,
                "jobs",
                $$"""{"jobNamespace":"{{SqliteNamespace}}","jobName":"echo"}"""
            );
            var values = new Dictionary<string, string>(OpenApiExamples.RouteValues, StringComparer.Ordinal)
            {
                ["jobRef"] = JsonNode.Parse(await enqueued.Content.ReadAsStringAsync(ct))!["jobRef"]!.GetValue<string>(),
                ["jobNamespace"] = SqliteNamespace,
                ["jobName"] = "recurring-ping",
                ["scheduleName"] = "every-5-minutes",
                ["calendarName"] = "daily",
                ["tenantName"] = "acme",
                ["version"] = "1",
            };
            foreach (var (key, operation) in operations)
            {
                var gap = key.IndexOf(' ', StringComparison.Ordinal);
                var (method, path) = (key[..gap], key[(gap + 1)..]);
                foreach (var parameter in Elements(operation["parameters"]).Where(p => p?["in"]?.GetValue<string>() == "path"))
                {
                    var name = parameter!["name"]!.GetValue<string>();
                    var pattern = parameter["schema"]!["pattern"]!.GetValue<string>();
                    var stored = values[name];
                    var expected = await StatusAsync(client, method, path, operation, values, name, stored);
                    if (method == "GET" && (int)expected is >= 200 and < 300)
                    {
                        string[] spellings = name.EndsWith("Ref", StringComparison.Ordinal)
                            ? [stored[..4] + stored[4..].ToUpperInvariant(), stored[..4].ToUpperInvariant() + stored[4..], $" {stored}"]
                            :
                            [
                                stored.ToUpperInvariant(),
                                char.ToUpperInvariant(stored[0]) + stored[1..],
                                "-" + stored,
                                stored + "-",
                                stored + ".",
                            ];
                        foreach (var spelling in spellings)
                        {
                            var answered = await StatusAsync(client, method, path, operation, values, name, spelling);
                            if (answered == expected)
                            {
                                compared++;
                                if (!PatternMatches(pattern, spelling))
                                {
                                    wrong.Add($"{key} {name}: {Escaped(spelling)} reads the target, and the pattern refuses it.");
                                }
                            }
                        }
                    }

                    var refused = await StatusAsync(client, method, path, operation, values, name, "bad key");
                    var declared = operation["responses"]?["400"] is not null;
                    if (refused != (declared ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound))
                    {
                        wrong.Add($"{key} {name}: \"bad key\" answered {(int)refused}.");
                    }
                }
            }
        });

        Assert.True(compared > 60, $"only {compared} spellings compared; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// On a host whose ledger is named, every ref a route takes in its path or as a filter, the reads and the controls alike,
    /// refuses an address to another ledger before it is used: the 400 whose reasonCode is ledger-mismatch.
    /// </summary>
    [Fact]
    public async Task Every_ref_a_route_takes_refuses_an_address_to_another_ledger()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var wrong = new List<string>();
        var sent = 0;
        await WithSqliteHostAsync(
            async client =>
            {
                var ct = TestContext.Current.CancellationToken;
                var values = new Dictionary<string, string>(OpenApiExamples.RouteValues, StringComparer.Ordinal)
                {
                    ["jobNamespace"] = SqliteNamespace,
                };
                foreach (var (key, operation) in operations)
                {
                    var gap = key.IndexOf(' ', StringComparison.Ordinal);
                    var (method, path) = (key[..gap], key[(gap + 1)..]);
                    foreach (var parameter in Elements(operation["parameters"]))
                    {
                        var name = parameter!["name"]!.GetValue<string>();
                        if (!name.EndsWith("Ref", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        sent++;
                        var foreign = values[name.EndsWith("JobRef", StringComparison.Ordinal) ? "jobRef" : name] + "@zz";
                        var inPath = parameter["in"]!.GetValue<string>() == "path";
                        var url = PathPlaceholders(path)
                            .Aggregate(path, (filled, placeholder) =>
                                filled.Replace(
                                    $"{{{placeholder}}}",
                                    placeholder == name && inPath ? foreign : Uri.EscapeDataString(values[placeholder]),
                                    StringComparison.Ordinal
                                )
                            );
                        var body = OpenApiExamples.Requests.GetValueOrDefault($"{method} {path[3..]}");
                        using var request = new HttpRequestMessage(
                            new HttpMethod(method),
                            "/acta/api" + url + (inPath ? "" : $"?{name}={Uri.EscapeDataString(foreign)}")
                        )
                        {
                            Content = body is null ? null : new StringContent(body.Trim(), Encoding.UTF8, "application/json"),
                        };
                        request.Headers.Add("X-Acta-Control", "true");
                        using var response = await client.SendAsync(request, ct);
                        var text = await response.Content.ReadAsStringAsync(ct);
                        var reason = text.Length == 0 ? null : JsonNode.Parse(text)?["reasonCode"]?.GetValue<string>();
                        if (response.StatusCode != HttpStatusCode.BadRequest || reason != RouteTable.LedgerMismatchReasonCode)
                        {
                            wrong.Add($"{key} {name}: answered {(int)response.StatusCode} with reasonCode {reason ?? "(none)"}.");
                        }
                    }
                }
            },
            ledgerName: "eu"
        );

        Assert.True(sent > 25, $"only {sent} refs sent; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// A name a route reads from its path, or a list reads as a filter, is held to the cap its pattern states: given a name
    /// of 64 or 128 characters, or one past either, the server answers the 400 exactly when the pattern refuses the name.
    /// A filter is also sent empty and as white space alone, and the server answers the 400 exactly when its pattern
    /// refuses the value.
    /// </summary>
    [Fact]
    public async Task Every_name_is_held_to_the_cap_its_pattern_states()
    {
        var operations = Operations(await ActaOpenApiDocument.GenerateAsync());
        var wrong = new List<string>();
        var compared = new Dictionary<string, int>(StringComparer.Ordinal) { ["path"] = 0, ["query"] = 0 };
        int[] lengths =
        [
            NameSyntax.DefaultMaxLength,
            NameSyntax.DefaultMaxLength + 1,
            NameSyntax.ExtendedMaxLength,
            NameSyntax.ExtendedMaxLength + 1,
        ];
        string[] names = [.. lengths.Select(length => new string('a', length))];
        string[] filters = [.. names, ""];
        await WithSqliteHostAsync(async client =>
        {
            var values = new Dictionary<string, string>(OpenApiExamples.RouteValues, StringComparer.Ordinal)
            {
                ["jobNamespace"] = SqliteNamespace,
            };
            foreach (var (key, operation) in operations)
            {
                var gap = key.IndexOf(' ', StringComparison.Ordinal);
                var (method, path) = (key[..gap], key[(gap + 1)..]);
                if (operation["responses"]?["400"] is null)
                {
                    continue;
                }

                foreach (var parameter in Elements(operation["parameters"]))
                {
                    var name = parameter!["name"]!.GetValue<string>();
                    var location = parameter["in"]!.GetValue<string>();
                    if (
                        location is not ("path" or "query")
                        || parameter["schema"]?["pattern"]?.GetValue<string>() is not { } pattern
                        || name.EndsWith("Ref", StringComparison.Ordinal)
                    )
                    {
                        continue;
                    }

                    // A query filter is sent on a read alone, so a long name never reaches a write it would act on.
                    if (location == "query" && method != "GET")
                    {
                        continue;
                    }

                    var maxLength = parameter["schema"]?["maxLength"]?.GetValue<int>();
                    foreach (var value in location == "path" ? names : filters)
                    {
                        var answered =
                            location == "path"
                                ? await StatusAsync(client, method, path, operation, values, name, value)
                                : await QueryStatusAsync(client, path, operation, values, name, value);
                        compared[location]++;
                        var matchesSchema = PatternMatches(pattern, value) && (maxLength is not { } cap || value.Length <= cap);
                        if ((answered == HttpStatusCode.BadRequest) == matchesSchema)
                        {
                            var sent = value.Length >= NameSyntax.DefaultMaxLength ? $"{value.Length} characters" : Escaped(value);
                            wrong.Add(
                                $"{key} {location} {name}: {sent} answered {(int)answered}, and the schema {(matchesSchema ? "takes" : "refuses")} it."
                            );
                        }
                    }
                }
            }
        });

        Assert.True(compared["path"] > 250, $"only {compared["path"]} path names compared; the walk is broken.");
        Assert.True(compared["query"] > 90, $"only {compared["query"]} query filters compared; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    // A read with the route's keys from values, its required query parameters, and one name filter set to the value given;
    // a job name filter also names the namespace it needs.
    private static async Task<HttpStatusCode> QueryStatusAsync(
        HttpClient client,
        string path,
        JsonNode operation,
        Dictionary<string, string> values,
        string name,
        string value
    )
    {
        var url = PathPlaceholders(path)
            .Aggregate(path, (filled, key) => filled.Replace($"{{{key}}}", Uri.EscapeDataString(values[key]), StringComparison.Ordinal));
        var query = Elements(operation["parameters"])
            .Where(parameter => parameter?["in"]?.GetValue<string>() == "query" && parameter["required"]?.GetValue<bool>() == true)
            .Select(parameter => parameter!["name"]!.GetValue<string>())
            .Where(key => key != name)
            .Select(key => $"{key}={Uri.EscapeDataString(values[key])}")
            .Append($"{name}={Uri.EscapeDataString(value)}")
            .ToList();
        if (name == "jobName" && !query.Any(pair => pair.StartsWith("jobNamespace=", StringComparison.Ordinal)))
        {
            query.Add($"jobNamespace={Uri.EscapeDataString(values["jobNamespace"])}");
        }

        using var response = await client.GetAsync(
            "/acta/api" + url + "?" + string.Join('&', query),
            TestContext.Current.CancellationToken
        );
        return response.StatusCode;
    }

    // One call with the route's keys from values and one key in the spelling given, confirmed, with its example body.
    private static async Task<HttpStatusCode> StatusAsync(
        HttpClient client,
        string method,
        string path,
        JsonNode operation,
        Dictionary<string, string> values,
        string name,
        string spelling
    )
    {
        var url = PathPlaceholders(path)
            .Aggregate(path, (filled, key) =>
                filled.Replace($"{{{key}}}", Uri.EscapeDataString(key == name ? spelling : values[key]), StringComparison.Ordinal)
            );
        var required = Elements(operation["parameters"])
            .Where(parameter => parameter?["in"]?.GetValue<string>() == "query" && parameter["required"]?.GetValue<bool>() == true)
            .Select(parameter => parameter!["name"]!.GetValue<string>())
            .Select(key => $"{key}={Uri.EscapeDataString(values[key])}")
            .ToList();
        var body = OpenApiExamples.Requests.GetValueOrDefault($"{method} {path[3..]}");
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            "/acta/api" + url + (required.Count == 0 ? "" : "?" + string.Join('&', required))
        )
        {
            Content = body is null ? null : new StringContent(body.Trim(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acta-Control", "true");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Acta.Tests.Contracts;

// Seeded differential harness ported from the calendar fuzz corpus: mutates every kind and checks four invariants
// over each generated definition (exception safety, compiler/schema agreement, canonical recompile stability, and
// bounded evaluation across two time zones).
public sealed partial class CalendarDefinitionSchemaTests
{
    private const int DifferentialSeed = 20261207;
    private const int DifferentialTarget = 2000;

    private static readonly TimeZoneInfo LjubljanaZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Ljubljana");

    [Fact]
    public void Seeded_differential_mutants_satisfy_compile_schema_hash_and_evaluation_invariants()
    {
        const string closed = """{"kind":"weekly-availability","dateOverrides":{"2027-01-01":[]}}""";
        string[] seeds =
        [
            Weekly,
            closed,
            Daily,
            $$"""{"kind":"union","description":"Either.","of":[{{Weekly}}]}""",
            """{"kind":"union","description":"Either.","of":[{"kind":"explicit-instants","instants":["2027-01-15T16:00:00Z"]}]}""",
            $$"""{"kind":"intersection","description":"Both.","of":[{{Weekly}},{{closed}}]}""",
            $$"""{"kind":"subtraction","description":"Open but not closed.","from":{{Weekly}},"minus":{{closed}}}""",
            """{"kind":"explicit-instants","description":"Launch days.","timeZone":"schedule","instants":["2027-01-15T16:00:00Z","2027-01-15T18:00:00+02:00","2027-01-16T09:30","2027-01-16T09:30:15"]}""",
            """{"kind":"daily-local-time","description":"Twice a day.","timeZone":"UTC","times":["09:00","17:30:15"],"days":["Monday","Tuesday"],"excludedDates":["2027-12-25"]}""",
            """{"kind":"business-day","description":"Month end.","timeZone":"UTC","select":"last","period":"month","nth":2,"businessDays":["Monday","Tuesday","Wednesday"],"holidays":["2027-12-27"],"time":"08:00"}""",
            """{"kind":"business-day","select":"first","period":"quarter","time":"09:00:30"}""",
            $$"""{"kind":"at-opening","description":"When the office opens.","availability":{{Weekly}}}""",
            "{\"kind\":\"at-opening\",\"availability\":{\"kind\":\"subtraction\",\"from\":{\"kind\":\"intersection\",\"of\":["
                + closed
                + ","
                + closed
                + "]},\"minus\":{\"kind\":\"union\",\"of\":["
                + closed
                + "]}}}",
            $$"""{"kind":"union","of":[{{Daily}},{"kind":"at-opening","availability":{{closed}}},{"kind":"union","of":[{{Daily}}]}]}""",
            """{"kind":"weekly-availability","weekly":[{"days":["Saturday"],"windows":[["00:00","24:00"],["22:00","02:00"]]}]}""",
            """{"$schema":"https://useacta.net/schemas/calendar-definition-v1.json","kind":"daily-local-time","times":["09:00"]}""",
        ];
        string[] names =
        [
            "kind",
            "description",
            "timeZone",
            "instants",
            "times",
            "days",
            "excludedDates",
            "select",
            "period",
            "nth",
            "businessDays",
            "holidays",
            "time",
            "availability",
            "of",
            "weekly",
            "dateOverrides",
            "excludedRanges",
            "from",
            "minus",
            "to",
            "fromUtc",
            "toUtc",
            "windows",
            "$schema",
            "note",
            "x",
            "Kind",
            "Days",
            "2027-01-01",
            "2027-02-30",
            "2027-03-05",
            "9999-12-31",
            "January 1",
        ];
        string[] pool =
        [
            "null",
            "true",
            "false",
            "0",
            "1",
            "2",
            "2.0",
            "31",
            "32",
            "-1",
            "1.5",
            "1e1",
            "\"\"",
            "\" \"",
            "\"x\"",
            "[]",
            "{}",
            "[[]]",
            "[\"09:00\",\"17:00\"]",
            "[[\"09:00\",\"17:00\"]]",
            "[\"09:00\"]",
            "[\"Monday\"]",
            "[\"2027-01-01\"]",
            "[\"17:00\",\"09:00\"]",
            "[\"09:00\",\"24:00\"]",
            "[\"09:00\",\"09:00\"]",
            "\"09:00\"",
            "\"24:00\"",
            "\"23:59:59\"",
            "\"9:00\"",
            "\"09:00:60\"",
            "\"00:00\"",
            "\"17:00\"",
            "\"24:00:00\"",
            "\"2027-01-01\"",
            "\"2027-02-30\"",
            "\"2027-13-01\"",
            "\"2028-02-29\"",
            "\"0000-01-01\"",
            "\"9999-12-31\"",
            "\"2027-08-20\"",
            "\"2027-07-01\"",
            "\"2027-01-15T16:00:00Z\"",
            "\"2027-01-15T16:00\"",
            "\"2027-01-15T16:00:30\"",
            "\"2027-01-15T16:00:00+02:00\"",
            "\"2027-01-15T24:00:00Z\"",
            "\"2027-01-15T16:00:00+15:00\"",
            "\"2027-01-04T16:00:00Z\"",
            "\"2027-01-05T10:00:00Z\"",
            "\"Monday\"",
            "\"monday\"",
            "\"MONDAY\"",
            "\"Funday\"",
            "\"Sunday\"",
            "\"UTC\"",
            "\" UTC \"",
            "\"schedule\"",
            "\"Europe/Ljubljana\"",
            "\"Mars/Olympus\"",
            "\"America/Argentina\"",
            "\"Area/Location\"",
            "\"localtime\"",
            "\"Central European Standard Time\"",
            "\"first\"",
            "\"last\"",
            "\"week\"",
            "\"month\"",
            "\"quarter\"",
            "\"year\"",
            "\"First\"",
            "\"explicit-instants\"",
            "\"daily-local-time\"",
            "\"business-day\"",
            "\"at-opening\"",
            "\"union\"",
            "\"weekly-availability\"",
            "\"intersection\"",
            "\"subtraction\"",
            "{\"from\":\"2027-08-01\",\"to\":\"2027-08-15\"}",
            "{\"from\":\"2027-08-01\",\"to\":\"9999-12-31\"}",
            "{\"fromUtc\":\"2027-01-05T10:00:00Z\",\"toUtc\":\"2027-01-05T11:00:00Z\"}",
            "{\"days\":[\"Monday\"],\"windows\":[[\"09:00\",\"17:00\"]]}",
            "{\"2027-01-01\":[]}",
            "{\"9999-12-31\":[[\"09:00\",\"17:00\"]]}",
            "{\"2027-01-01\":[[\"10:00\",\"12:00\"]]}",
            Weekly,
            closed,
            Daily,
        ];

        var write = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var random = new Random(DifferentialSeed);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new List<string>(seeds.Length + 512);
        var failures = new List<string>();
        var acceptedCount = 0;
        var refusedCount = 0;
        var probeAt = new DateTime(2027, 1, 4, 12, 0, 0, DateTimeKind.Utc);
        TimeZoneInfo[] zones = [TimeZoneInfo.Utc, LjubljanaZone];

        void Check(string json)
        {
            var compiledInAnyRole = false;
            foreach (var role in new[] { CalendarRoleCode.Occurrence, CalendarRoleCode.Availability })
            {
                CompiledCalendar? compiled = null;
                try
                {
                    compiled = CalendarDefinition.Compile(role, json);
                }
                catch (CalendarDefinitionException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    failures.Add($"[compile-throw] {role}: {ex.GetType().Name}: {ex.Message} | {json}");
                    continue;
                }

                compiledInAnyRole = true;
                if (!PassesSchema(json))
                {
                    failures.Add($"[schema-refused-accepted] {role}: {json}");
                }

                try
                {
                    var recompiled = CalendarDefinition.Compile(role, compiled.CanonicalJson);
                    if (
                        !string.Equals(recompiled.ContentHash, compiled.ContentHash, StringComparison.Ordinal)
                        || !recompiled.CanonicalJson.Span.SequenceEqual(compiled.CanonicalJson.Span)
                    )
                    {
                        failures.Add($"[hash-drift] {role}: {compiled.ContentHash} != {recompiled.ContentHash} | {json}");
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"[recompile-throw] {role}: {ex.GetType().Name}: {ex.Message} | {json}");
                }

                foreach (var zone in zones)
                {
                    try
                    {
                        if (role == CalendarRoleCode.Occurrence)
                        {
                            _ = compiled.Calendar!.GetNextOccurrence(new CalendarContext(probeAt, zone));
                        }
                        else
                        {
                            _ = compiled.Availability!.GetWindowAtOrAfter(new AvailabilityContext(probeAt, zone));
                        }
                    }
                    catch (InvalidOperationException ex) when (IsClosedSourceError(ex.Message)) { }
                    catch (Exception ex)
                    {
                        failures.Add($"[eval-throw] {role} in {zone.Id}: {ex.GetType().Name}: {ex.Message} | {json}");
                    }
                }
            }

            if (compiledInAnyRole)
            {
                acceptedCount++;
                if (queue.Count < 1000)
                {
                    queue.Add(json);
                }
            }
            else
            {
                refusedCount++;
            }
        }

        foreach (var seed in seeds)
        {
            var normalized = JsonNode.Parse(seed)!.ToJsonString(write);
            if (seen.Add(normalized))
            {
                Check(normalized);
            }
        }

        while (seen.Count < DifferentialTarget + seeds.Length && failures.Count < 25)
        {
            var root = JsonNode.Parse(Pick(random, queue));
            var mutations = random.Next(10) switch
            {
                < 6 => 1,
                < 9 => 2,
                _ => 3,
            };
            for (var i = 0; i < mutations; i++)
            {
                root = Mutate(random, root, names, pool, seeds);
            }

            var json = root?.ToJsonString(write) ?? "null";
            if (json.Length > 4000 || !seen.Add(json))
            {
                continue;
            }

            Check(json);
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(acceptedCount >= 100, $"expected at least 100 accepted mutants, got {acceptedCount}.");
        Assert.True(refusedCount >= 100, $"expected at least 100 refused mutants, got {refusedCount}.");
    }

    private static bool IsClosedSourceError(string message) =>
        message.Contains("close the calendar", StringComparison.Ordinal)
        || message.Contains("close the source", StringComparison.Ordinal)
        || message.Contains("stays open past", StringComparison.Ordinal)
        || message.Contains("do not open together", StringComparison.Ordinal);

    private static T Pick<T>(Random random, IReadOnlyList<T> list) => list[random.Next(list.Count)];

    private static List<(JsonNode? Parent, string? Key, int Index, JsonNode? Node)> Slots(JsonNode? root)
    {
        var slots = new List<(JsonNode?, string?, int, JsonNode?)> { (null, null, -1, root) };
        Walk(root, slots);
        return slots;

        static void Walk(JsonNode? node, List<(JsonNode?, string?, int, JsonNode?)> slots)
        {
            if (node is JsonObject obj)
            {
                foreach (var (key, value) in obj.ToList())
                {
                    slots.Add((obj, key, -1, value));
                    Walk(value, slots);
                }
            }
            else if (node is JsonArray array)
            {
                for (var i = 0; i < array.Count; i++)
                {
                    slots.Add((array, null, i, array[i]));
                    Walk(array[i], slots);
                }
            }
        }
    }

    private static string Tweak(Random random, string s)
    {
        if (s.Length == 0)
        {
            return "x";
        }

        var at = random.Next(s.Length);
        switch (random.Next(12))
        {
            case 0:
                return s.ToUpperInvariant();
            case 1:
                return s.ToLowerInvariant();
            case 2:
                return char.IsUpper(s[0]) ? char.ToLowerInvariant(s[0]) + s[1..] : char.ToUpperInvariant(s[0]) + s[1..];
            case 3:
                return s + "\n";
            case 4:
                return s + " ";
            case 5:
                return " " + s;
            case 6:
                return s.Remove(at, 1);
            case 7:
                return s.Insert(at, s[at].ToString());
            case 8:
            {
                var digits = Enumerable.Range(0, s.Length).Where(i => char.IsAsciiDigit(s[i])).ToList();
                if (digits.Count == 0)
                {
                    return s + "0";
                }
                var d = Pick(random, digits);
                return s[..d] + (char)('0' + random.Next(10)) + s[(d + 1)..];
            }
            case 9:
                return s.Replace(':', '.');
            case 10:
                return s.Insert(at, Pick(random, ":-TZ+0123456789 ".ToCharArray()).ToString());
            default:
                return s.Replace('-', '/');
        }
    }

    private static JsonNode? Mutate(Random random, JsonNode? root, string[] names, string[] pool, string[] seeds)
    {
        var (parent, key, index, node) = Pick(random, Slots(root));
        void Put(JsonNode? value)
        {
            if (parent is JsonObject o)
            {
                o[key!] = value;
            }
            else if (parent is JsonArray a)
            {
                a[index] = value;
            }
            else
            {
                root = value;
            }
        }

        switch (random.Next(10))
        {
            case 0:
                Put(JsonNode.Parse(Pick(random, pool)));
                break;
            case 1:
                Put(JsonNode.Parse(Pick(random, seeds)));
                break;
            case 2 when node is JsonObject obj && obj.Count > 0:
                obj.Remove(Pick(random, obj.Select(p => p.Key).ToList()));
                break;
            case 3 when node is JsonObject obj:
                obj[Pick(random, names)] = JsonNode.Parse(Pick(random, pool));
                break;
            case 4 when node is JsonObject obj && obj.Count > 0:
            {
                var old = Pick(random, obj.Select(p => p.Key).ToList());
                var value = obj[old];
                obj.Remove(old);
                obj[random.Next(2) == 0 ? Tweak(random, old) : Pick(random, names)] = value;
                break;
            }
            case 5 when node is JsonArray arr && arr.Count > 0:
                arr.RemoveAt(random.Next(arr.Count));
                break;
            case 6 when node is JsonArray arr:
                arr.Add(JsonNode.Parse(Pick(random, pool)));
                break;
            case 7 when node is JsonArray arr && arr.Count > 0:
                arr.Add(JsonNode.Parse(arr[random.Next(arr.Count)]?.ToJsonString() ?? "null"));
                break;
            case 8 when node is JsonArray arr:
                arr.Clear();
                break;
            default:
                if (node is JsonValue v && v.TryGetValue<string>(out var text))
                {
                    Put(JsonValue.Create(Tweak(random, text)));
                }
                else
                {
                    Put(JsonNode.Parse(Pick(random, pool)));
                }
                break;
        }

        return root;
    }
}

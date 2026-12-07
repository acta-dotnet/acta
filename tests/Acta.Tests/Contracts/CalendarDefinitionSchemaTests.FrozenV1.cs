using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.Tests.Docs;
using Xunit;

namespace Acta.Tests.Contracts;

// Frozen 1.0 calendar-definition contract: every 1.0 kind (both roles of union included) is pinned in
// CalendarDefinitionV1.frozen.json with its SHA-256 content hash and first occurrences or windows. No 1.x change may
// alter what a 1.0 definition hashes to or computes.
public sealed partial class CalendarDefinitionSchemaTests
{
    [Fact]
    public void Frozen_v1_definitions_keep_their_schema_validity_content_hash_and_first_answers()
    {
        var baselinePath = Path.Combine(
            DocSampleExtraction.RepoRoot,
            "tests",
            "Acta.Tests",
            "Contracts",
            "CalendarDefinitionV1.frozen.json"
        );
        var entries = JsonNode.Parse(File.ReadAllText(baselinePath))!.AsArray();
        var covered = new HashSet<(CalendarRoleCode Role, string Kind)>();
        var mismatches = new List<string>();

        foreach (var raw in entries)
        {
            var entry = raw!.AsObject();
            var name = entry["name"]!.GetValue<string>();
            var role = entry["role"]!.GetValue<string>() == "availability" ? CalendarRoleCode.Availability : CalendarRoleCode.Occurrence;
            var definitionJson = entry["definition"]!.ToJsonString();
            var expectedHash = entry["contentHash"]!.GetValue<string>();
            var atUtc = DateTime.Parse(
                entry["atUtc"]!.GetValue<string>(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
            );
            var zone = TimeZoneInfo.FindSystemTimeZoneById(entry["timeZone"]!.GetValue<string>());
            var expectedFirst = entry["first"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();

            if (!PassesSchema(definitionJson))
            {
                mismatches.Add($"{name}: published schema refused frozen 1.0 definition.");
            }

            var compiled = CalendarDefinition.Compile(role, definitionJson);
            covered.Add((role, compiled.Kind));
            if (!string.Equals(expectedHash, compiled.ContentHash, StringComparison.Ordinal))
            {
                mismatches.Add($"{name}: hash drift expected {expectedHash} actual {compiled.ContentHash}.");
            }

            var actualFirst = EvaluateFirst(compiled, atUtc, zone, expectedFirst.Count);
            if (!expectedFirst.SequenceEqual(actualFirst, StringComparer.Ordinal))
            {
                mismatches.Add(
                    $"{name}: evaluation drift expected [{string.Join(", ", expectedFirst)}] actual [{string.Join(", ", actualFirst)}]."
                );
            }
        }

        foreach (var kind in CalendarDefinition.AvailabilityKinds)
        {
            Assert.Contains((CalendarRoleCode.Availability, kind), covered);
        }
        foreach (var kind in CalendarDefinition.OccurrenceKinds)
        {
            Assert.Contains((CalendarRoleCode.Occurrence, kind), covered);
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static List<string> EvaluateFirst(CompiledCalendar compiled, DateTime atUtc, TimeZoneInfo zone, int count)
    {
        var results = new List<string>(count);
        var cursor = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc);
        if (compiled.Role == CalendarRoleCode.Occurrence)
        {
            while (results.Count < count && compiled.Calendar!.GetNextOccurrence(new CalendarContext(cursor, zone)) is { } next)
            {
                results.Add(next.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                cursor = next;
            }
        }
        else
        {
            while (results.Count < count && compiled.Availability!.GetWindowAtOrAfter(new AvailabilityContext(cursor, zone)) is { } window)
            {
                var start = window.StartUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                var end = window.EndUtc is { } e ? e.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "open";
                results.Add($"{start}/{end}");
                if (window.EndUtc is not { } nextCursor)
                {
                    break;
                }
                cursor = nextCursor;
            }
        }

        return results;
    }
}

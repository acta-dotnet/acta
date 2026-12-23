using System.Text.Json;

namespace Acta;

/// <summary>
/// The durable-name manifest a definition stores, the text <see cref="JobDescriptor.DurableNames"/> carries, read into
/// each name's guard by kind and name (<c>none</c> for a name without one) and the kinds whose names were not all read.
/// </summary>
internal sealed class DurableNameManifest
{
    public readonly IReadOnlyDictionary<(string Kind, string Name), string> Guards;
    public readonly IReadOnlySet<string> Unknown;

    public DurableNameManifest(IReadOnlyDictionary<(string Kind, string Name), string> Guards, IReadOnlySet<string> Unknown)
    {
        this.Guards = Guards;
        this.Unknown = Unknown;
    }

    /// <summary>The manifest of a handler no generator read: no name, and every kind unknown.</summary>
    public const string AllUnknown = """{"manifest":1,"names":[],"unknown":["child","signal","step","timer","variable"]}""";

    /// <summary>The manifest <paramref name="descriptor"/> stores.</summary>
    public static string Of(JobDescriptor descriptor) => descriptor.DurableNames ?? AllUnknown;

    /// <summary>
    /// The manifest <paramref name="text"/> holds. A text that is not a manifest of version 1, such as one a newer
    /// build stored, reads as <see cref="AllUnknown"/>, so a compare proves nothing from it.
    /// </summary>
    public static DurableNameManifest Parse(string text) => TryParse(text) ?? TryParse(AllUnknown)!;

    private static DurableNameManifest? TryParse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.GetProperty("manifest").GetInt32() != 1)
            {
                return null;
            }

            var guards = new Dictionary<(string Kind, string Name), string>();
            foreach (var entry in root.GetProperty("names").EnumerateArray())
            {
                var key = (entry.GetProperty("kind").GetString()!, entry.GetProperty("name").GetString()!);
                var guard = entry.TryGetProperty("guard", out var declared) ? declared.GetString() ?? throw new FormatException() : "none";
                // A step name called with two guards keeps both, in the manifest's order, so a change to either shows.
                guards[key] = guards.TryGetValue(key, out var other) ? $"{other}/{guard}" : guard;
            }

            return new(
                guards,
                root.GetProperty("unknown").EnumerateArray().Select(kind => kind.GetString()!).ToHashSet(StringComparer.Ordinal)
            );
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

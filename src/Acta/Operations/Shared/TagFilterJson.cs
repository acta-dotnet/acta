using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Acta;

/// <summary>
/// Canonicalizes tag filters into the <c>[{"tag_name", "tag_value_search"}]</c> JSON projection the
/// provider SQL matches against; the shape is a contract with the stores' tag-filter queries.
/// </summary>
internal static class TagFilterJson
{
    public static string? Normalize(IReadOnlyList<TagFilter>? filters, string queryName)
    {
        if (filters is null || filters.Count == 0)
        {
            return null;
        }

        if (filters.Count > TagLimits.MaxFiltersPerQuery)
        {
            throw new InvalidQueryException($"{queryName} tag filters are limited to {TagLimits.MaxFiltersPerQuery} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            for (var i = 0; i < filters.Count; i++)
            {
                var filter = filters[i] ?? throw new InvalidQueryException("Tag filter entries must not be null.");
                string name;
                try
                {
                    name = NameSyntax.CanonicalizeDataName(
                        filter.Name,
                        $"Tags[{i}].{nameof(TagFilter.Name)}",
                        TagLimits.MaxNameLength,
                        reserveSystem: true
                    );
                    if (filter.Value is { } value)
                    {
                        TextLimits.ValidateDisplayValue(value, $"Tags[{i}].{nameof(TagFilter.Value)}", TagLimits.MaxValueLength);
                    }
                }
                catch (ArgumentException ex)
                {
                    throw new InvalidQueryException(ex.Message);
                }

                if (!seen.Add(name))
                {
                    throw new InvalidQueryException($"{queryName} contains duplicate tag filter name '{name}'.");
                }

                writer.WriteStartObject();
                writer.WriteString("tag_name", name);
                writer.WriteString("tag_value_search", TagValueSearch.Normalize(filter.Value));
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

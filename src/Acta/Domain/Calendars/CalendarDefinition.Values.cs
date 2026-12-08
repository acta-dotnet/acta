using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Acta;

internal static partial class CalendarDefinition
{
    [GeneratedRegex(@"^[A-Za-z]+(/[A-Za-z0-9_+-]+)+\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IanaZoneId();

    // The values a definition is made of, read with their paths: a window, a weekday, a date, a time, an instant, a
    // zone, a list, and the check that an object holds only its own members. The kinds are in CalendarDefinition.cs.
    private sealed partial class DefinitionReader
    {
        private List<LocalWindow> Windows(JsonElement? e, string path) => ListOf(e, path, Window);

        private List<DayOfWeek> Weekdays(JsonElement? e, string path) => ListOf(e, path, Weekday, "list at least one weekday.");

        private List<DateOnly> Dates(JsonElement? e, string path) => ListOf(e, path, ListedDate);

        private List<TimeOnly> Times(JsonElement? e, string path) =>
            ListOf(e, path, (item, itemPath) => Time(item, itemPath), "list at least one time.");

        /// <summary>
        /// The items of a list, each read at its own path by <paramref name="read"/>, which names an item's problem and
        /// answers null for it. An empty list is told <paramref name="emptyProblem"/> when one is given.
        /// </summary>
        private List<T> ListOf<T>(JsonElement? e, string path, Func<JsonElement, string, T?> read, string? emptyProblem = null)
            where T : struct
        {
            var values = new List<T>();
            var i = 0;
            foreach (var item in Items(e, path))
            {
                if (read(item, $"{path}[{i++}]") is { } value)
                {
                    values.Add(value);
                }
            }

            if (emptyProblem is not null && e is { ValueKind: JsonValueKind.Array } listed && listed.GetArrayLength() == 0)
            {
                Problem(path, emptyProblem);
            }

            return values;
        }

        private LocalWindow? Window(JsonElement item, string path)
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2)
            {
                Problem(path, "a window is a pair [\"09:00\", \"17:00\"].");
                return null;
            }

            var start = Time(item[0], $"{path}[0]");
            var endText = item[1].ValueKind == JsonValueKind.String ? item[1].GetString() : null;
            var endOfDay = endText == "24:00";
            var end = endOfDay ? TimeOnly.MinValue : Time(item[1], $"{path}[1]");
            if (start is null || end is null)
            {
                return null;
            }

            if (!endOfDay && end == start)
            {
                Problem(path, "a window ends after it starts; an overnight window ends on the next date.");
                return null;
            }

            return new LocalWindow(start.Value, end.Value, endOfDay);
        }

        private DayOfWeek? Weekday(JsonElement item, string path)
        {
            // By exact name alone: an enum parse would also take a number, a padded name, a comma-separated list, or another case.
            var day =
                item.ValueKind == JsonValueKind.String
                    ? Array.FindIndex(WeekdayNames, name => name.Equals(item.GetString(), StringComparison.Ordinal))
                    : -1;
            if (day >= 0)
            {
                return (DayOfWeek)day;
            }

            Problem(path, "a weekday is Monday to Sunday, spelled exactly so.");
            return null;
        }

        private DateOnly? ListedDate(JsonElement item, string path)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                return Date(item.GetString()!, path);
            }

            Problem(path, "a date is a string yyyy-MM-dd.");
            return null;
        }

        private TimeOnly? Time(JsonElement? e, string path)
        {
            if (
                e is { ValueKind: JsonValueKind.String } s
                && !Hour24(s.GetString()!, 0)
                && TimeOnly.TryParseExact(s.GetString(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            )
            {
                return time;
            }

            if (e is not null)
            {
                Problem(path, "a time is HH:mm or HH:mm:ss.");
            }

            return null;
        }

        private DateOnly? Date(JsonElement? e, string path)
        {
            if (e is { ValueKind: JsonValueKind.String } s)
            {
                return Date(s.GetString()!, path);
            }

            if (e is not null)
            {
                Problem(path, "a date is yyyy-MM-dd.");
            }

            return null;
        }

        private DateOnly? Date(string text, string path)
        {
            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return date;
            }

            Problem(path, $"'{text}' is not a date yyyy-MM-dd.");
            return null;
        }

        private DateTime? Instant(JsonElement? e, string path)
        {
            // UTC with its Z only: text with no offset would be read in this host's own zone, and one form is one way to
            // be right.
            if (
                e is { ValueKind: JsonValueKind.String } s
                && !Hour24(s.GetString()!, 11)
                && DateTime.TryParseExact(
                    s.GetString(),
                    "yyyy-MM-dd'T'HH:mm:ss'Z'",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var at
                )
            )
            {
                return at;
            }

            if (e is not null)
            {
                Problem(path, "an instant is UTC with a Z, yyyy-MM-ddTHH:mm:ssZ.");
            }

            return null;
        }

        // Hour 24 is a window's end and nothing else. The runtime's parsers read it as midnight from .NET 11 on and
        // refuse it before, and the runtime a host runs on must not decide whether a stored definition compiles.
        private static bool Hour24(string text, int at) => text.Length > at + 1 && text[at] == '2' && text[at + 1] == '4';

        private string? Choice(JsonElement? e, string path, params string[] choices)
        {
            if (e is { ValueKind: JsonValueKind.String } s && choices.Contains(s.GetString()))
            {
                return s.GetString();
            }

            if (e is not null)
            {
                Problem(path, $"one of {string.Join(", ", choices)}.");
            }

            return null;
        }

        private TimeZoneInfo? Zone(JsonElement e, string path)
        {
            if (Optional(e, "timeZone") is not { } z)
            {
                return null;
            }

            if (z.ValueKind != JsonValueKind.String)
            {
                Problem($"{path}.timeZone", "\"schedule\" for the schedule's zone, or an IANA zone id.");
                return null;
            }

            var id = z.GetString()!;
            if (id == "schedule")
            {
                return null;
            }

            if (id != "UTC" && !IanaZoneId().IsMatch(id))
            {
                Problem($"{path}.timeZone", $"'{id}' is not a zone id: use \"schedule\", \"UTC\", or an IANA id such as Europe/Ljubljana.");
                return null;
            }

            if (!TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
            {
                Problem($"{path}.timeZone", $"'{id}' is not a zone this host knows.");
                return null;
            }

            return NegativeDaylightTime.Corrected(zone);
        }

        private IEnumerable<JsonElement> Items(JsonElement? e, string path)
        {
            if (e is not { } array)
            {
                yield break;
            }

            if (array.ValueKind != JsonValueKind.Array)
            {
                Problem(path, "a list.");
                yield break;
            }

            foreach (var item in array.EnumerateArray())
            {
                if (++_items > MaxItems)
                {
                    Problem(path, $"the definition lists more than {MaxItems} items.");
                    yield break;
                }

                yield return item;
            }
        }

        private JsonElement? Required(JsonElement e, string path, string name)
        {
            if (e.TryGetProperty(name, out var value))
            {
                return value;
            }

            Problem($"{path}.{name}", "required.");
            return null;
        }

        private static JsonElement? Optional(JsonElement e, string name) => e.TryGetProperty(name, out var value) ? value : null;

        // A kind's members: its own, and the two every kind has.
        private void Known(JsonElement e, string path, params string[] names)
        {
            // The root alone may name the schema its file is written against.
            Only(e, path, "this kind", path == "$" ? [.. CommonProperties, SchemaProperty, .. names] : [.. CommonProperties, .. names]);
            if (path == "$" && Optional(e, SchemaProperty) is { ValueKind: not JsonValueKind.String })
            {
                Problem($"{path}.{SchemaProperty}", "a string naming the schema this file is written against.");
            }

            if (
                Optional(e, "description") is { } d
                && (d.ValueKind != JsonValueKind.String || d.GetString()!.EnumerateRunes().Count() > 512)
            )
            {
                Problem($"{path}.description", "a string of at most 512 characters.");
            }
        }

        // The members of an object that is no kind, a weekly rule or an excluded range: its own and no other.
        private void Only(JsonElement e, string path, string owner, params string[] names)
        {
            foreach (var property in e.EnumerateObject())
            {
                if (!names.Contains(property.Name))
                {
                    Problem($"{path}.{property.Name}", $"not a property of {owner}.");
                }
            }
        }

        private void Problem(string path, string message) => Problems.Add($"{path}: {message}");
    }
}

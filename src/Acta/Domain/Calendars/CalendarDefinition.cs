using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Acta;

/// <summary>
/// The catalog's declarative calendar language: a JSON document with a <c>kind</c>, validated and compiled into an
/// <see cref="IActaCalendar"/> or an <see cref="IActaAvailabilityCalendar"/>, which the evaluator asks. Pure and
/// bounded; every problem is reported with its path.
/// Availability kinds: weekly-availability, union, intersection, subtraction. Occurrence kinds: explicit-instants,
/// daily-local-time, business-day, at-opening, union. Operands are inline, so a definition is self-contained.
/// </summary>
internal static partial class CalendarDefinition
{
    /// <summary>The most bytes a definition may hold; a catalog row is content an operator edits, not a dataset.</summary>
    internal const int MaxBytes = 64 * 1024;

    internal const int MaxDepth = 16;

    /// <summary>List items one definition may hold in total, instants and dates included.</summary>
    internal const int MaxItems = 5000;

    internal static readonly string[] AvailabilityKinds = ["weekly-availability", "union", "intersection", "subtraction"];

    internal static readonly string[] OccurrenceKinds = ["explicit-instants", "daily-local-time", "business-day", "at-opening", "union"];

    /// <summary>Compiles <paramref name="json"/> for <paramref name="role"/>, or throws <see cref="CalendarDefinitionException"/> listing every problem.</summary>
    public static CompiledCalendar Compile(CalendarRoleCode role, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Compile(role, Encoding.UTF8.GetBytes(json));
    }

    /// <summary>The same compile over the definition as a row stores it, so a reader never decodes it only to encode it again.</summary>
    public static CompiledCalendar Compile(CalendarRoleCode role, ReadOnlyMemory<byte> utf8)
    {
        if (role is not (CalendarRoleCode.Occurrence or CalendarRoleCode.Availability))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "A calendar is an occurrence source or an availability calendar.");
        }

        if (utf8.Length > MaxBytes)
        {
            throw new CalendarDefinitionException([$"$: the definition is {utf8.Length} bytes; the limit is {MaxBytes}."]);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                utf8,
                new JsonDocumentOptions
                {
                    MaxDepth = MaxDepth,
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowDuplicateProperties = false,
                }
            );
        }
        catch (JsonException ex)
        {
            throw new CalendarDefinitionException([$"$: the definition cannot be read: {ex.Message}"]);
        }
        catch (InvalidOperationException)
        {
            // AllowDuplicateProperties = false unescapes member names during parse, which throws on a lone UTF-16 surrogate.
            // Re-parse without the duplicate check so CheckStrings names every bad member by path.
            using var probe = JsonDocument.Parse(
                utf8,
                new JsonDocumentOptions { MaxDepth = MaxDepth, CommentHandling = JsonCommentHandling.Disallow }
            );
            var problems = CheckStrings(probe.RootElement);
            throw new CalendarDefinitionException(problems.Count > 0 ? problems : ["$: text holds half of a surrogate pair."]);
        }

        using (document)
        {
            var root = document.RootElement;
            var surrogateProblems = CheckStrings(root);
            if (surrogateProblems.Count > 0)
            {
                throw new CalendarDefinitionException(surrogateProblems);
            }

            var reader = new DefinitionReader();
            var compiled = role == CalendarRoleCode.Availability ? reader.Availability(root, "$") : (object?)reader.Occurrence(root, "$");
            if (reader.Problems.Count > 0)
            {
                throw new CalendarDefinitionException(reader.Problems);
            }

            var canonical = Canonical(root);
            if (canonical.Length > MaxBytes)
            {
                throw new CalendarDefinitionException([
                    $"$: the definition is {canonical.Length} bytes as stored; the limit is {MaxBytes}.",
                ]);
            }

            return new CompiledCalendar(
                root.GetProperty("kind").GetString()!,
                role,
                canonical,
                Convert.ToHexStringLower(SHA256.HashData(canonical)),
                compiled as IActaCalendar,
                compiled as IActaAvailabilityCalendar
            );
        }
    }

    /// <summary>Reads every string and member name before the walk so lone UTF-16 surrogates report by path instead of throwing.</summary>
    private static List<string> CheckStrings(JsonElement root)
    {
        var problems = new List<string>();
        Walk(root, "$", map: false, problems);
        return problems;

        static void Walk(JsonElement element, string path, bool map, List<string> problems)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    try
                    {
                        _ = element.GetString();
                    }
                    catch (InvalidOperationException)
                    {
                        problems.Add($"{path}: text holds half of a surrogate pair.");
                    }
                    break;

                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        string? name = null;
                        try
                        {
                            name = property.Name;
                        }
                        catch (InvalidOperationException)
                        {
                            problems.Add($"{path}: text holds half of a surrogate pair.");
                        }

                        if (name is not null)
                        {
                            var childPath = map ? $"{path}['{name}']" : $"{path}.{name}";
                            Walk(property.Value, childPath, map: !map && name == "dateOverrides", problems);
                        }
                        else
                        {
                            Walk(property.Value, path, map: false, problems);
                        }
                    }
                    break;

                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        Walk(item, $"{path}[{i++}]", map: false, problems);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// The definition without insignificant whitespace and without the root's <c>$schema</c>, the one form the content
    /// hash is taken over: the schema a file names is an editor's aid and no part of the calendar.
    /// </summary>
    private static byte[] Canonical(JsonElement root)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, StoredJson.WriterOptions with { SkipValidation = true }))
        {
            writer.WriteStartObject();
            foreach (var member in root.EnumerateObject())
            {
                if (!member.NameEquals(SchemaProperty))
                {
                    member.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private const string SchemaProperty = "$schema";

    /// <summary>Walks one definition, collecting every problem with its path, and builds the calendars of the kinds it finds.</summary>
    private sealed partial class DefinitionReader
    {
        // A kind that reads local times also takes timeZone; a kind that only combines other definitions has no zone of its own.
        private static readonly string[] CommonProperties = ["kind", "description"];

        // In the enum's own order, so a name's index is its day.
        private static readonly string[] WeekdayNames = Enum.GetNames<DayOfWeek>();

        private static readonly string[] TimeFormats = ["HH:mm", "HH:mm:ss"];

        private static readonly string[] LocalInstantFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"];

        private int _items;

        public List<string> Problems { get; } = [];

        public string? Kind(JsonElement e, string path)
        {
            if (e.ValueKind != JsonValueKind.Object)
            {
                Problem(path, "a definition is an object with a kind.");
                return null;
            }

            if (!e.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
            {
                Problem($"{path}.kind", "a definition names its kind.");
                return null;
            }

            return kind.GetString();
        }

        public IActaAvailabilityCalendar? Availability(JsonElement e, string path)
        {
            var kind = Kind(e, path);
            switch (kind)
            {
                case null:
                    return null;
                case "weekly-availability":
                    return Weekly(e, path);
                case "union":
                    return Operands(e, path, Availability) is { } union ? new UnionAvailabilityCalendar(union) : null;
                case "intersection":
                    return Operands(e, path, Availability) is { } all ? new IntersectionAvailabilityCalendar(all) : null;
                case "subtraction":
                {
                    Known(e, path, "from", "minus");
                    var from = Required(e, path, "from") is { } f ? Availability(f, $"{path}.from") : null;
                    var minus = Required(e, path, "minus") is { } m ? Availability(m, $"{path}.minus") : null;
                    return from is not null && minus is not null ? new SubtractionAvailabilityCalendar(from, minus) : null;
                }
                default:
                    Problem(
                        $"{path}.kind",
                        OccurrenceKinds.Contains(kind)
                            ? $"'{kind}' is an occurrence source; an availability calendar is one of {string.Join(", ", AvailabilityKinds)}."
                            : $"'{kind}' is not an availability kind; use one of {string.Join(", ", AvailabilityKinds)}."
                    );
                    return null;
            }
        }

        public IActaCalendar? Occurrence(JsonElement e, string path)
        {
            var kind = Kind(e, path);
            switch (kind)
            {
                case null:
                    return null;
                case "explicit-instants":
                    return Instants(e, path);
                case "daily-local-time":
                    return Daily(e, path);
                case "business-day":
                    return Business(e, path);
                case "at-opening":
                {
                    Known(e, path, "availability");
                    var availability = Required(e, path, "availability") is { } a ? Availability(a, $"{path}.availability") : null;
                    return availability is null ? null : new AtOpeningCalendar(availability);
                }
                case "union":
                    return Operands(e, path, Occurrence) is { } sources ? new UnionCalendar(sources) : null;
                default:
                    Problem(
                        $"{path}.kind",
                        AvailabilityKinds.Contains(kind)
                            ? $"'{kind}' is an availability calendar; an occurrence source is one of {string.Join(", ", OccurrenceKinds)}."
                            : $"'{kind}' is not an occurrence kind; use one of {string.Join(", ", OccurrenceKinds)}."
                    );
                    return null;
            }
        }

        private WeeklyAvailabilityCalendar? Weekly(JsonElement e, string path)
        {
            Known(e, path, "timeZone", "weekly", "dateOverrides", "excludedRanges");
            var zone = Zone(e, path);
            var weekly = new Dictionary<DayOfWeek, List<LocalWindow>>();
            var rules = Optional(e, "weekly");
            if (rules is { } r)
            {
                var i = 0;
                foreach (var rule in Items(r, $"{path}.weekly"))
                {
                    var rulePath = $"{path}.weekly[{i++}]";
                    if (rule.ValueKind != JsonValueKind.Object)
                    {
                        Problem(rulePath, "a weekly rule is an object with days and windows.");
                        continue;
                    }

                    Only(rule, rulePath, "a weekly rule", "days", "windows");
                    var days = Weekdays(Required(rule, rulePath, "days"), $"{rulePath}.days");
                    var windows = Windows(Required(rule, rulePath, "windows"), $"{rulePath}.windows");
                    // Only a date override closes its date with an empty list; a rule with no window opens nothing.
                    if (
                        rule.TryGetProperty("windows", out var listed)
                        && listed.ValueKind == JsonValueKind.Array
                        && listed.GetArrayLength() == 0
                    )
                    {
                        Problem($"{rulePath}.windows", "list at least one window.");
                    }

                    foreach (var day in days)
                    {
                        (weekly.TryGetValue(day, out var list) ? list : weekly[day] = []).AddRange(windows);
                    }
                }
            }

            var overrides = new Dictionary<DateOnly, IReadOnlyList<LocalWindow>>();
            if (Optional(e, "dateOverrides") is { } o)
            {
                if (o.ValueKind != JsonValueKind.Object)
                {
                    Problem($"{path}.dateOverrides", "date overrides map a date to its windows.");
                }
                else
                {
                    foreach (var property in o.EnumerateObject())
                    {
                        var overridePath = $"{path}.dateOverrides['{property.Name}']";
                        if (Date(property.Name, overridePath) is { } date)
                        {
                            overrides[date] = Windows(property.Value, overridePath);
                        }
                    }
                }
            }

            var exclusions = ListOf(Optional(e, "excludedRanges"), $"{path}.excludedRanges", Exclusion);

            if (weekly.Count == 0 && overrides.Count == 0)
            {
                Problem(path, "a weekly-availability needs weekly rules or date overrides.");
            }

            return Problems.Count > 0
                ? null
                : new WeeklyAvailabilityCalendar(
                    zone,
                    weekly.ToDictionary(p => p.Key, p => (IReadOnlyList<LocalWindow>)p.Value),
                    overrides,
                    exclusions
                );
        }

        private ExplicitInstantsCalendar? Instants(JsonElement e, string path)
        {
            Known(e, path, "timeZone", "instants");
            var zone = Zone(e, path);
            var utc = new List<DateTime>();
            var local = new List<DateTime>();
            var i = 0;
            foreach (var item in Items(Required(e, path, "instants"), $"{path}.instants"))
            {
                var itemPath = $"{path}.instants[{i++}]";
                if (item.ValueKind != JsonValueKind.String)
                {
                    Problem(itemPath, "an instant is a string.");
                    continue;
                }

                var text = item.GetString()!;
                var hour24 = Hour24(text, 11);
                if (
                    !hour24
                    && DateTimeOffset.TryParseExact(
                        text,
                        "yyyy-MM-dd'T'HH:mm:ssK",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var offset
                    )
                    && (text.EndsWith('Z') || text[^6] is '+' or '-')
                )
                {
                    utc.Add(offset.UtcDateTime);
                }
                else if (
                    !hour24
                    && DateTime.TryParseExact(text, LocalInstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
                )
                {
                    local.Add(DateTime.SpecifyKind(at, DateTimeKind.Unspecified));
                }
                else
                {
                    Problem(
                        itemPath,
                        $"'{text}' is neither a UTC instant (2027-01-15T16:00:00Z) nor a local date-time (2027-01-15T16:00)."
                    );
                }
            }

            if (Optional(e, "instants") is { ValueKind: JsonValueKind.Array } listed && listed.GetArrayLength() == 0)
            {
                Problem($"{path}.instants", "list at least one instant.");
            }

            return Problems.Count > 0 ? null : new ExplicitInstantsCalendar(zone, utc, local);
        }

        private DailyLocalTimeCalendar? Daily(JsonElement e, string path)
        {
            Known(e, path, "timeZone", "times", "days", "excludedDates");
            var zone = Zone(e, path);
            var times = Times(Required(e, path, "times"), $"{path}.times");
            List<DayOfWeek> days = Optional(e, "days") is { } d ? Weekdays(d, $"{path}.days") : [.. Enum.GetValues<DayOfWeek>()];
            List<DateOnly> excluded = Optional(e, "excludedDates") is { } x ? Dates(x, $"{path}.excludedDates") : [];
            return Problems.Count > 0 ? null : new DailyLocalTimeCalendar(zone, times, days.ToHashSet(), excluded.ToHashSet());
        }

        private BusinessDayCalendar? Business(JsonElement e, string path)
        {
            Known(e, path, "timeZone", "select", "period", "nth", "businessDays", "holidays", "time");
            var zone = Zone(e, path);
            var select = Choice(Required(e, path, "select"), $"{path}.select", "first", "last");
            var period = Choice(Required(e, path, "period"), $"{path}.period", "week", "month", "quarter", "year");
            var nth = 1;
            var nthValid = true;
            if (Optional(e, "nth") is { } n)
            {
                // A whole number however JSON spells it, 2 and 2.0 alike, as a schema's integer is.
                if (
                    n.ValueKind != JsonValueKind.Number
                    || !n.TryGetDouble(out var whole)
                    || whole < 1
                    || whole > 31
                    || whole != Math.Floor(whole)
                )
                {
                    Problem($"{path}.nth", "nth is a whole number from 1 to 31.");
                    nthValid = false;
                }
                else
                {
                    nth = (int)whole;
                }
            }

            List<DayOfWeek> businessDays = Optional(e, "businessDays") is { } b
                ? Weekdays(b, $"{path}.businessDays")
                : [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
            var uniqueDays = businessDays.ToHashSet();
            if (nthValid && period is not null && uniqueDays.Count > 0)
            {
                var max = MaxBusinessDays(period, uniqueDays);
                if (nth > max)
                {
                    Problem($"{path}.nth", $"nth is at most {max} here: no {period} holds more of these weekdays.");
                }
            }

            List<DateOnly> holidays = Optional(e, "holidays") is { } h ? Dates(h, $"{path}.holidays") : [];
            var time = Time(Required(e, path, "time"), $"{path}.time");
            return Problems.Count > 0
                ? null
                : new BusinessDayCalendar(
                    zone,
                    select == "last",
                    Enum.Parse<BusinessPeriod>(period!, ignoreCase: true),
                    nth,
                    uniqueDays,
                    holidays.ToHashSet(),
                    time!.Value
                );
        }

        private static int MaxBusinessDays(string period, HashSet<DayOfWeek> days)
        {
            var n = days.Count;
            return period switch
            {
                "week" => n,
                "month" => (4 * n)
                    + Enumerable
                        .Range(0, 7)
                        .Max(start => Enumerable.Range(0, 3).Count(offset => days.Contains((DayOfWeek)((start + offset) % 7)))),
                "quarter" => (13 * n) + 1,
                _ => int.MaxValue,
            };
        }

        private List<T>? Operands<T>(JsonElement e, string path, Func<JsonElement, string, T?> operand)
            where T : class
        {
            Known(e, path, "of");
            var of = Required(e, path, "of");
            var operands = new List<T>();
            var i = 0;
            foreach (var item in Items(of, $"{path}.of"))
            {
                if (operand(item, $"{path}.of[{i++}]") is { } compiled)
                {
                    operands.Add(compiled);
                }
            }

            if (of is { ValueKind: JsonValueKind.Array } listed && listed.GetArrayLength() == 0)
            {
                Problem($"{path}.of", "list at least one operand.");
            }

            return Problems.Count > 0 ? null : operands;
        }

        private ExcludedRange? Exclusion(JsonElement e, string path)
        {
            if (e.ValueKind != JsonValueKind.Object)
            {
                Problem(path, "an excluded range is {from, to} as dates or {fromUtc, toUtc} as instants.");
                return null;
            }

            if (e.TryGetProperty("fromUtc", out _) || e.TryGetProperty("toUtc", out _))
            {
                Only(e, path, "an excluded range of instants", "fromUtc", "toUtc");
                var from = Instant(Required(e, path, "fromUtc"), $"{path}.fromUtc");
                var to = Instant(Required(e, path, "toUtc"), $"{path}.toUtc");
                if (from is { } f && to is { } t && t <= f)
                {
                    Problem(path, "toUtc must be after fromUtc.");
                }

                return from is null || to is null ? null : new ExcludedRange(null, null, from, to);
            }

            Only(e, path, "an excluded range of dates", "from", "to");
            var fromDate = Date(Required(e, path, "from"), $"{path}.from");
            var toDate = Date(Required(e, path, "to"), $"{path}.to");
            if (fromDate is { } fd && toDate is { } td && td < fd)
            {
                Problem(path, "to must not be before from.");
            }

            return fromDate is null || toDate is null ? null : new ExcludedRange(fromDate, toDate, null, null);
        }
    }
}

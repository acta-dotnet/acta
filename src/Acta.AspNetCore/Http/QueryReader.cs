using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Acta.AspNetCore;

/// <summary>
/// One request's query string, read with predictable failures: an absent or empty value is null, and the first
/// malformed one is kept, so a list answers it as a 400 before any read runs instead of silently ignoring a filter.
/// </summary>
internal sealed class QueryReader(HttpRequest request)
{
    private string? _error;

    /// <summary>Builds a list's query, or throws the first malformed value as <see cref="InvalidQueryException"/>.</summary>
    public static TQuery Bind<TQuery>(HttpRequest request, Func<QueryReader, TQuery> bind)
    {
        var reader = new QueryReader(request);
        var query = bind(reader);
        return reader._error is { } error ? throw new InvalidQueryException(error) : query;
    }

    /// <summary>The request, for a list addressed under a route key it parses itself.</summary>
    public HttpContext Http => request.HttpContext;

    public string? Text(string name)
    {
        var raw = request.Query[name];
        return raw.Count == 0 || string.IsNullOrEmpty(raw[0]) ? null : raw[0];
    }

    /// <summary>A value the route itself carries, for a list addressed under its target.</summary>
    public string Route(string name) => RouteKeys.Value(request.HttpContext, name);

    /// <summary>
    /// Repeated <c>tag</c> filters: each value is <c>name</c> or <c>name:value</c> (split on the first colon; values may
    /// contain colons). Name syntax is validated downstream by the query service, which maps invalid names to a 400
    /// through the endpoint's <see cref="InvalidQueryException"/> guard.
    /// </summary>
    public IReadOnlyList<TagFilter>? Tags()
    {
        var raw = request.Query["tag"];
        if (raw.Count == 0)
        {
            return null;
        }

        var filters = new List<TagFilter>(raw.Count);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            // `name` alone, or `name:value`. A trailing colon ("env:") carries no value and must match
            // the tag by name (any value), so an empty value part collapses back to a name-only filter.
            var separator = item.IndexOf(':', StringComparison.Ordinal);
            var value = separator < 0 ? null : item[(separator + 1)..];
            var filterName = separator < 0 ? item : item[..separator];
            filters.Add(string.IsNullOrEmpty(value) ? new TagFilter(filterName) : new TagFilter(filterName, value));
        }

        return filters.Count == 0 ? null : filters;
    }

    /// <summary>A job-ref filter: absent is null, and one that does not parse is the 400 every ref-valued parameter gives.</summary>
    public JobLookup? Job(string name)
    {
        if (Text(name) is not { } text)
        {
            return null;
        }

        if (JobRef.TryParse(text, out var job))
        {
            return JobLookup.ByRef(job);
        }

        _error ??= $"{name} is not a valid job ref.";
        return null;
    }

    /// <summary>A worker-ref filter: absent is null, and one that does not parse is the 400.</summary>
    public WorkerRef? Worker(string name)
    {
        if (Text(name) is not { } text)
        {
            return null;
        }

        if (WorkerRef.TryParse(text, out var worker))
        {
            return worker;
        }

        _error ??= $"{name} is not a valid worker ref.";
        return null;
    }

    public int? Int(string name) =>
        Text(name) is not { } text ? null
        : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : Malformed<int>(name, "integer");

    /// <summary>An integer that is at least 1, as a count is; a smaller one is the 400 naming the parameter.</summary>
    public int? PositiveInt(string name)
    {
        var value = Int(name);
        if (value is < 1)
        {
            _error ??= $"Query parameter '{name}' must be at least 1.";
        }
        return value;
    }

    public long? Long(string name) =>
        Text(name) is not { } text ? null
        : long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : Malformed<long>(name, "integer");

    public bool? Bool(string name) =>
        Text(name) is not { } text ? null
        : bool.TryParse(text, out var value) ? value
        : Malformed<bool>(name, "boolean");

    // ISO-8601 and nothing else: a date, or a date and a time with an optional Z or offset, read as UTC when it names
    // no zone. A general parse reads 11.12.2026 as 12 November and answers another day's rows with no refusal.
    private static readonly string[] InstantFormats = ["yyyy-MM-dd", "yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    // A clock that counts nanoseconds writes eight or nine fraction digits, as Go's and Java's do. An instant here keeps
    // seven, so the rest is cut; refusing them would refuse those clients' own "now".
    private static string CutToTicks(string text)
    {
        var point = text.IndexOf('.', StringComparison.Ordinal);
        var end = point + 1;
        while (point >= 0 && end < text.Length && char.IsAsciiDigit(text[end]))
        {
            end++;
        }
        return end - point - 1 is 8 or 9 ? string.Concat(text.AsSpan(0, point + 8), text.AsSpan(end)) : text;
    }

    public DateTime? DateTime(string name) =>
        Text(name) is not { } text ? null
        : System.DateTime.TryParseExact(
            CutToTicks(text),
            InstantFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var value
        )
            ? value
        : Malformed<System.DateTime>(name, "ISO-8601 timestamp");

    /// <summary>
    /// A <c>[Code]</c>-family enum by its exact dotted-kebab wire name, through the family's generated <c>FromCode</c>
    /// parser (such as <c>EntityKindExtensions.FromCode</c>) rather than the .NET member name; an unknown code is the 400, and so is
    /// <c>unspecified</c>, which no stored row carries.
    /// </summary>
    public TEnum? Code<TEnum>(string name, Func<string, TEnum> fromCode)
        where TEnum : struct, System.Enum
    {
        if (Text(name) is not { } text)
        {
            return null;
        }

        try
        {
            var code = fromCode(text);
            if (!EqualityComparer<TEnum>.Default.Equals(code, default))
            {
                return code;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Answered below, as unspecified is.
        }
        return Malformed<TEnum>(name, $"{typeof(TEnum).Name} value");
    }

    private T? Malformed<T>(string name, string what)
        where T : struct
    {
        _error ??= $"Query parameter '{name}' is not a valid {what}.";
        return null;
    }
}

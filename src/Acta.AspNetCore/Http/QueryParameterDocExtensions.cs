using System.Collections.Immutable;
using Microsoft.AspNetCore.Builder;

namespace Acta.AspNetCore;

internal static class QueryParameterDocExtensions
{
    /// <summary>The keyset-paging pair every paged endpoint carries.</summary>
    public static readonly ImmutableArray<QueryParameterDoc> PagingCore =
    [
        new("pageSize", QueryParameterKind.Int, "Rows per page, at most 100: a larger value is clamped to 100.", Minimum: 1, Default: 50),
        new("cursor", QueryParameterKind.String, "Opaque keyset cursor from the previous page's nextCursor; omit for the first page."),
    ];

    /// <summary>The opt-in filter-wide total most paged endpoints support unconditionally.</summary>
    public static readonly ImmutableArray<QueryParameterDoc> IncludeTotal =
    [
        new("includeTotal", QueryParameterKind.Bool, "Also compute the filter-wide row count (an extra aggregate read)."),
    ];

    /// <summary>The flag that widens one job's timeline to its direct children.</summary>
    public static readonly ImmutableArray<QueryParameterDoc> IncludeChildren =
    [
        new(
            "includeChildren",
            QueryParameterKind.Bool,
            "Also list the events of the job's direct children, in the same timeline; needs the job. The read grows with the number of children."
        ),
    ];

    /// <summary>The repeatable exact-tag filter block (AND semantics across repeats).</summary>
    public static readonly ImmutableArray<QueryParameterDoc> TagFilter =
    [
        new(
            "tag",
            QueryParameterKind.String,
            "Exact tag filter as name or name:value; repeatable, and every repeat must match (AND).",
            Repeatable: true
        ),
    ];

    /// <summary>The exact event-code filter of the event lists.</summary>
    public static readonly ImmutableArray<QueryParameterDoc> EventCode =
    [
        new("eventCode", QueryParameterKind.String, "Exact event code as its kebab string.", CodeKind: "event"),
    ];

    /// <summary>The version a calendar family's reads show the definition of.</summary>
    public static readonly ImmutableArray<QueryParameterDoc> CalendarVersion =
    [
        new("version", QueryParameterKind.Long, "The version whose definition to show; omit for the current version, else the latest."),
    ];

    public static TBuilder WithQueryParameters<TBuilder>(this TBuilder builder, params QueryParameterDoc[] docs)
        where TBuilder : IEndpointConventionBuilder
    {
        foreach (var doc in docs)
        {
            builder.WithMetadata(doc);
        }
        return builder;
    }
}

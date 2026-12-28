namespace Acta;

/// <summary>
/// Filter and paging for <see cref="ISequences.ListAsync"/>; sequences are ordered by name ascending.
/// <c>NamePrefix</c> keeps the names that start with it, whatever its letter case, and null or blank keeps all;
/// <c>PageSize</c> null defaults to 50 and clamps at 100; <c>Cursor</c> is the previous page's
/// <see cref="IPagedResponse{T}.NextCursor"/>; <c>IncludeTotal</c> also counts every sequence the prefix matches.
/// </summary>
public sealed record ListSequencesQuery(string? NamePrefix = null, int? PageSize = null, string? Cursor = null, bool IncludeTotal = false);

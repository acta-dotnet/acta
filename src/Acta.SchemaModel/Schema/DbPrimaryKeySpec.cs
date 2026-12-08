namespace Acta;

/// <summary>
/// The primary-key declaration on an entity. <see cref="Columns"/> lists every column in
/// declaration order; <see cref="Manual"/> suppresses provider-native identity emission on an
/// otherwise-eligible single-column integer PK.
/// </summary>
internal sealed class DbPrimaryKeySpec
{
    public readonly string Name;
    public readonly IReadOnlyList<string> Columns;
    public readonly bool Manual;

    public DbPrimaryKeySpec(string Name, IReadOnlyList<string> Columns, bool Manual = false)
    {
        this.Name = Name;
        this.Columns = Columns;
        this.Manual = Manual;
    }

    /// <summary>
    /// Optional SQL Server override for <see cref="Columns"/> when SQL Server uses a different clustered key order;
    /// null uses <see cref="Columns"/> on every provider.
    /// </summary>
    public IReadOnlyList<string>? SqlServerColumns { get; init; }

    /// <summary>
    /// The composite key's provider-allocated column from <see cref="DbPrimaryKeyAttribute.Identity"/>; null when the
    /// key declares none.
    /// </summary>
    public string? Identity { get; init; }

    /// <summary>
    /// <c>true</c> when <see cref="DbPrimaryKeyAttribute.OptimizeForSequentialKey"/> opts the
    /// clustered PK into SQL Server <c>OPTIMIZE_FOR_SEQUENTIAL_KEY = ON</c>; no-op elsewhere.
    /// </summary>
    public bool OptimizeForSequentialKey { get; init; }

    /// <summary>Whether <paramref name="effectiveColumns"/> begins with <paramref name="prefix"/> in column order.</summary>
    public static bool LeadsWith(IReadOnlyList<string> effectiveColumns, IReadOnlyList<string> prefix)
    {
        if (effectiveColumns.Count < prefix.Count)
        {
            return false;
        }
        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(effectiveColumns[i], prefix[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}

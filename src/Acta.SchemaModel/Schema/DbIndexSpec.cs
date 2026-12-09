namespace Acta;

/// <summary>
/// One index declared on an entity; unique (<c>ux_*</c>) and non-unique (<c>ix_*</c>) declarations collapse onto this
/// shape with <see cref="IsUnique"/> as the discriminator. <see cref="Columns"/> are the key columns in declaration
/// order; <see cref="Descending"/>, <see cref="Include"/>, and <see cref="Filter"/> are null when absent;
/// <see cref="Usage"/> names the access pattern the index serves, for documentation only.
/// </summary>
internal sealed class DbIndexSpec
{
    public readonly string Name;
    public readonly IReadOnlyList<string> Columns;
    public readonly IReadOnlyList<string>? Descending;
    public readonly IReadOnlyList<string>? Include;
    public readonly string? Filter;
    public readonly string Usage;
    public readonly bool IsUnique;

    public DbIndexSpec(
        string Name,
        IReadOnlyList<string> Columns,
        IReadOnlyList<string>? Descending,
        IReadOnlyList<string>? Include,
        string? Filter,
        string Usage,
        bool IsUnique
    )
    {
        this.Name = Name;
        this.Columns = Columns;
        this.Descending = Descending;
        this.Include = Include;
        this.Filter = Filter;
        this.Usage = Usage;
        this.IsUnique = IsUnique;
    }

    /// <summary><see cref="DbIndexAttribute.Dialects"/>; null on every provider.</summary>
    public IReadOnlyList<string>? Dialects { get; init; }

    /// <summary>
    /// <c>true</c> when <see cref="DbIndexAttribute.OmitWhenPrimaryKeyLeads"/> omits this index on dialects whose
    /// effective primary key already leads with <see cref="Columns"/>.
    /// </summary>
    public bool OmitWhenPrimaryKeyLeads { get; init; }

    /// <summary><see cref="DbUniqueIndexAttribute.SqlServerFillFactor"/>; 0 keeps the server default.</summary>
    public int SqlServerFillFactor { get; init; }
}

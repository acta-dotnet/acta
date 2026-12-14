namespace Acta;

/// <summary>
/// Required on every persisted property.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
internal sealed class DbColumnAttribute : Attribute
{
    /// <summary>
    /// Code column: the property is a byte-backed <c>[CodeKind]</c> enum, stored as <see cref="DbKind.Byte"/>.
    /// </summary>
    public DbColumnAttribute(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Non-enum column: declares the physical storage <see cref="DbKind"/> explicitly. Use on non-enum properties.
    /// </summary>
    public DbColumnAttribute(string name, DbKind kind)
    {
        Name = name;
        Kind = kind;
    }

    public string Name { get; }
    public DbKind Kind { get; }

    /// <summary>
    /// Required for <see cref="DbKind.AsciiString"/> and <see cref="DbKind.UnicodeString"/>, where -1 is max; ignored elsewhere.
    /// </summary>
    public int Size { get; init; }

    /// <summary>
    /// The column holds a name, a key or a search projection compared bytewise, so a provider whose default collation folds case gives it a
    /// binary one (SQL Server <c>Latin1_General_100_BIN2_UTF8</c>); PostgreSQL and SQLite already compare exactly.
    /// </summary>
    public bool CaseExact { get; init; }

    /// <summary>
    /// How many values an identity column's sequence reserves at a time on PostgreSQL, rendered as its <c>CACHE</c>; 0 keeps
    /// the default of one. SQL Server's identity caches by default and SQLite has no such setting, so neither renders it.
    /// </summary>
    public int IdentityCache { get; init; }

    /// <summary>
    /// On SQL Server the identity draws its values in session ranges (docs/sql-internals.md, "Job and event ids"). The
    /// PostgreSQL family and SQLite keep one ascending identity.
    /// </summary>
    public bool IdentityRanged { get; init; }

    /// <summary>
    /// SQL Server keeps this <see cref="DbKind.UtcInstant"/> to the whole second, as <c>datetime2(0)</c>
    /// (docs/sql-internals.md, "Job and event ids"). PostgreSQL and SQLite keep their full precision.
    /// </summary>
    public bool SqlServerWholeSeconds { get; init; }

    /// <summary>
    /// Server-side default. <see cref="DbDefault.None"/> emits no DEFAULT clause (caller supplies the
    /// value at INSERT); any other value renders the provider-native DEFAULT clause (mapping table on
    /// <see cref="DbDefault"/>). The generator emits <c>ACTA0403</c> on
    /// <see cref="DbKind"/> / <see cref="DbDefault"/> mismatches.
    /// </summary>
    public DbDefault Default { get; init; } = DbDefault.None;

    /// <summary>
    /// SQL expression for a store-generated (computed) column; <c>null</c> = an ordinary column.
    /// References sibling snake_case column names and must be ANSI-portable (the same literal renders on
    /// every provider). Generated columns are read-only: never bound on INSERT/UPDATE, read back on SELECT.
    /// The servers store them; SQLite computes them on read. Mutually exclusive with
    /// <see cref="Default"/>.
    /// </summary>
    public string? Generated { get; init; }
}

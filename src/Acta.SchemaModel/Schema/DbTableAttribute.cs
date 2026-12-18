namespace Acta;

// Schema attribute family. All names declared on these attributes are explicit
// lower_snake_case and schema-relative (the schema component is the install-time provider option).
// See docs/architecture-decisions.md, "Storage and naming", for the decisions.

/// <summary>
/// Required on every <see cref="IEntity"/> implementation.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class DbTableAttribute(string name) : Attribute
{
    /// <summary>
    /// Snake_case table name (no schema prefix; schema is the install-time provider option).
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// Opts this table into SQL Server <c>DATA_COMPRESSION = PAGE</c> (large/cold tables only);
    /// no-op on providers without table-level compression.
    /// </summary>
    public bool PageCompression { get; init; }

    /// <summary>
    /// Opts this table into SQL Server <c>DATA_COMPRESSION = ROW</c> (append-heavy tables that want
    /// compact storage without page-dictionary compression stalls); no-op on providers without it.
    /// </summary>
    public bool RowCompression { get; init; }

    /// <summary>
    /// Opts this table out of SQL Server lock escalation, for a table one statement writes a thousand rows of while
    /// other sessions read it under locks; no-op on providers that do not escalate.
    /// </summary>
    public bool DisableLockEscalation { get; init; }

    /// <summary>
    /// Opts this table's indexes out of SQL Server page locks, for a table whose newest pages every writer changes while
    /// locking reads scan them; no-op on providers without page locks.
    /// </summary>
    public bool DisablePageLocks { get; init; }

    /// <summary>
    /// Native PostgreSQL heap <c>fillfactor</c> (10..100, 0 leaves the server default of 100), leaving per-page headroom
    /// for HOT updates on mutable tables whose updates keep indexed columns unchanged. Skipped on CockroachDB,
    /// YugabyteDB, SQL Server, and SQLite.
    /// </summary>
    public int FillFactor { get; init; }

    /// <summary>
    /// Opts this table into tighter native PostgreSQL autovacuum thresholds (<c>autovacuum_vacuum_scale_factor = 0.02</c>,
    /// <c>autovacuum_vacuum_cost_limit = 2000</c>) for high-churn mutable tables. Skipped on CockroachDB, YugabyteDB,
    /// SQL Server, and SQLite.
    /// </summary>
    public bool AggressiveAutovacuum { get; init; }

    /// <summary>
    /// Snake_case name of a sequence created beside the table on the server databases, for a number the table's
    /// operations draw in the order they ask; SQLite has no sequences and gets none.
    /// </summary>
    public string? Sequence { get; init; }
}

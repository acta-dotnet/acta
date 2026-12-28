namespace Acta;

/// <summary>
/// The ledger's named counters, one row per sequence: those an application takes numbers from (<c>jobs.Sequences</c>), and
/// Acta's own <c>locks_fence_seq</c>, which stands in for a database sequence where the database has none that hands its
/// numbers out in the order they are asked for. SQLite has no sequences, and YugabyteDB gives each connection a block of a
/// sequence's numbers; on PostgreSQL, SQL Server and CockroachDB that row does not exist.
/// </summary>
[DbTable("sequences")]
[DbPrimaryKey(Name = "pk_sequences", Columns = ["sequence_name"])]
internal sealed class SequenceEntity : IEntity
{
    /// <summary>The sequence's name: an application's, such as <c>invoice.2026</c>, or <c>locks_fence_seq</c>.</summary>
    [DbColumn("sequence_name", DbKind.AsciiString, Size = 64, CaseExact = true)]
    public string SequenceName { get; init; } = default!;

    /// <summary>The last number handed out. Taking the next one adds one to it under the row's lock.</summary>
    [DbColumn("last_value", DbKind.Int64)]
    public long LastValue { get; set; }
}

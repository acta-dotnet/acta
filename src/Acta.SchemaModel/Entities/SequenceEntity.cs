namespace Acta;

/// <summary>
/// A counter that stands in for a database sequence where the database has none that hands its numbers out in the order
/// they are asked for: SQLite has no sequences, and YugabyteDB gives each connection a block of a sequence's numbers.
/// One row per sequence, named as the sequence is on PostgreSQL, SQL Server and CockroachDB, where the table stays empty.
/// </summary>
[DbTable("sequences")]
[DbPrimaryKey(Name = "pk_sequences", Columns = ["sequence_name"])]
internal sealed class SequenceEntity : IEntity
{
    /// <summary>The sequence the row stands in for, such as <c>locks_fence_seq</c>.</summary>
    [DbColumn("sequence_name", DbKind.AsciiString, Size = 64, CaseExact = true)]
    public string SequenceName { get; init; } = default!;

    /// <summary>The last number handed out. Taking the next one adds one to it under the row's lock.</summary>
    [DbColumn("last_value", DbKind.Int64)]
    public long LastValue { get; set; }
}

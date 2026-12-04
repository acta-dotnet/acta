namespace Acta;

/// <summary>
/// Which ledger this database is: the table's one row, whose <see cref="Id"/> is always 1. A first deploy inserts it.
/// </summary>
[DbTable("ledgers")]
[DbPrimaryKey(Name = "pk_ledgers", Columns = ["ledger_id"], Manual = true)]
[DbCheck(Name = "ck_ledgers_single", Sql = "ledger_id = 1")]
internal sealed class LedgerEntity : IEntity<int>
{
    [DbColumn("ledger_id", DbKind.Int32, Default = DbDefault.One)]
    public int Id { get; init; }

    /// <summary>
    /// The ledger's name and its whole identity, written once from null by a deploy that configures
    /// <c>SqlProviderOptions.LedgerName</c>, and never changed after.
    /// </summary>
    [DbColumn("ledger_name", DbKind.AsciiString, Size = 16, CaseExact = true)]
    public string? LedgerName { get; init; }

    /// <summary>Display text for the ledger; written by a deploy that configures <c>SqlProviderOptions.DisplayName</c>, or by hand.</summary>
    [DbColumn("display_name", DbKind.UnicodeString, Size = 128)]
    public string? DisplayName { get; init; }

    /// <summary>Notes about the ledger; written by a deploy that configures <c>SqlProviderOptions.Description</c>, or by hand.</summary>
    [DbColumn("description", DbKind.UnicodeString, Size = 512)]
    public string? Description { get; init; }

    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; init; }
}

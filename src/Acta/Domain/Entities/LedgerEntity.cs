namespace Acta;

/// <summary>
/// Which ledger this database is: the table's one row, whose <see cref="Id"/> is always 1. A first deploy inserts it; an
/// operator may set the aliases and the display text, which Acta never writes.
/// </summary>
[DbTable("ledgers")]
[DbPrimaryKey(Name = "pk_ledgers", Columns = ["ledger_id"], Manual = true)]
[DbUniqueIndex(Name = "ux_ledgers_ref", Columns = ["ledger_ref"], Usage = "uniqueness")]
[DbCheck(Name = "ck_ledgers_single", Sql = "ledger_id = 1")]
internal sealed class LedgerEntity : IEntity<int>
{
    [DbColumn("ledger_id", DbKind.Int32, Default = DbDefault.One)]
    public int Id { get; init; }

    /// <summary>The ledger's public reference, rendered "ldg_" plus 32 hex digits; minted in C# by the first deploy.</summary>
    [DbColumn("ledger_ref", DbKind.Guid)]
    public Guid LedgerRef { get; init; }

    /// <summary>The ledger's name, written once from null by a deploy that configures <c>SqlProviderOptions.LedgerName</c>.</summary>
    [DbColumn("ledger_name", DbKind.AsciiString, Size = 16, CaseExact = true)]
    public string? LedgerName { get; init; }

    /// <summary>The other names the ledger answers to, comma-delimited; written only by hand.</summary>
    [DbColumn("ledger_aliases", DbKind.AsciiString, Size = 256, CaseExact = true)]
    public string? Aliases { get; init; }

    /// <summary>Display text for the ledger; written by a deploy that configures <c>SqlProviderOptions.DisplayName</c>, or by hand.</summary>
    [DbColumn("display_name", DbKind.UnicodeString, Size = 128)]
    public string? DisplayName { get; init; }

    /// <summary>Notes about the ledger; written by a deploy that configures <c>SqlProviderOptions.Description</c>, or by hand.</summary>
    [DbColumn("description", DbKind.UnicodeString, Size = 512)]
    public string? Description { get; init; }

    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; init; }
}

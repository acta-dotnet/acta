namespace Acta;

/// <summary>What every minted entity ref carries: its identity, and for an address the ledger's name or ref.</summary>
internal interface IEntityRef
{
    Guid Value { get; }

    string? Ledger { get; }
}

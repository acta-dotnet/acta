namespace Acta;

/// <summary>Which ledger this database is: the newest row of its <c>ledgers</c> table.</summary>
/// <param name="LedgerRef">The ledger's ref, given by the database's first deploy.</param>
/// <param name="LedgerName">The ledger's name; null until a deploy with <see cref="SqlProviderOptions.LedgerName"/> names it.</param>
/// <param name="LedgerAliases">The other names the ledger answers to, which an operator sets by hand.</param>
/// <param name="DisplayName">Display text for the ledger, which an operator sets by hand.</param>
/// <param name="Description">Notes about the ledger, which an operator sets by hand.</param>
/// <param name="CreatedAtUtc">When the ledger's row was added.</param>
public sealed record GetLedgerResponse(
    LedgerRef LedgerRef,
    string? LedgerName,
    IReadOnlyList<string> LedgerAliases,
    string? DisplayName,
    string? Description,
    DateTime CreatedAtUtc
);

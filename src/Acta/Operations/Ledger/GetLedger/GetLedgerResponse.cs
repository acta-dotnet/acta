namespace Acta;

/// <summary>Which ledger this database is: the name and the display text of the one row of its <c>ledgers</c> table.</summary>
/// <param name="LedgerName">The ledger's name; null until a deploy with <see cref="SqlProviderOptions.LedgerName"/> names it.</param>
/// <param name="DisplayName">Display text for the ledger, which a deploy writes from its host's options or an operator sets by hand.</param>
/// <param name="Description">Notes about the ledger, which a deploy writes from its host's options or an operator sets by hand.</param>
public sealed record GetLedgerResponse(string? LedgerName, string? DisplayName, string? Description);

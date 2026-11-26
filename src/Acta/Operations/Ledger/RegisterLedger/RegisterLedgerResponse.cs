namespace Acta;

/// <summary>
/// The ledger as the deploy found it, null when the database had none, and as the deploy leaves it once it commits.
/// </summary>
internal sealed record RegisterLedgerResponse(GetLedgerResponse? Existing, GetLedgerResponse Ledger);

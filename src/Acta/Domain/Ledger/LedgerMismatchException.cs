namespace Acta;

/// <summary>
/// Thrown by a lookup or a control given a ref addressed to a ledger this database is not, before the ref's identity is
/// used: its <see cref="JobRef.Ledger"/> is neither the ledger's name nor one of its aliases, and a ledger with no name
/// refuses every addressed ref. The message names the ref as given and this ledger. The HTTP API answers it 400 with the
/// reasonCode ledger-mismatch.
/// </summary>
public sealed class LedgerMismatchException(string message) : ActaException(message);

namespace Acta;

/// <summary>
/// Thrown by a lookup or a control given a ref addressed to a ledger this database is not, before the ref's identity is
/// used: its <see cref="JobRef.Ledger"/> is not the ledger's ref, its name, or one of its aliases, and a ledger with no
/// name answers to its ref alone. The message prints the ref bare and names in words the ledger it was addressed to and
/// this one. The HTTP API answers it 400 with the reasonCode ledger-mismatch.
/// </summary>
public sealed class LedgerMismatchException(string message) : ActaException(message);

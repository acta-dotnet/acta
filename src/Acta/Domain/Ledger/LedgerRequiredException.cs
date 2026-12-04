namespace Acta;

/// <summary>
/// Thrown by a call that reads or writes the host's own ledger on a hub, a host that selects no provider and reaches
/// other ledgers by their API alone. The HTTP API never reaches such a call: it answers a request that names no ledger
/// 400 with the reasonCode ledger-required.
/// </summary>
public sealed class LedgerRequiredException(string message) : ActaException(message);

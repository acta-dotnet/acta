using System.Data.Common;

namespace Acta;

/// <summary>The ledger read: on the caller's transaction when it holds one, else as the host's loaded copy.</summary>
internal sealed record GetLedgerQuery(DbTransaction? Transaction);

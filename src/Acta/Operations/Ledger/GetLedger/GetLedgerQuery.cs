using System.Data.Common;

namespace Acta;

/// <summary>The ledger read: on the caller's transaction when it holds one, else as the host's loaded copy.</summary>
internal sealed class GetLedgerQuery
{
    public readonly DbTransaction? Transaction;

    public GetLedgerQuery(DbTransaction? Transaction)
    {
        this.Transaction = Transaction;
    }
}

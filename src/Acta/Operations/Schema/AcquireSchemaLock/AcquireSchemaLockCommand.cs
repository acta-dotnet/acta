using System.Data.Common;

namespace Acta;

/// <summary>
/// The transaction to take the lock in, and the key of the installers it excludes: a schema's migrations
/// (<see cref="AcquireSchemaLockHandler.LockKey"/>), a schema's first ledger row
/// (<see cref="AcquireSchemaLockHandler.LedgerLockKey"/>), or a database's outbox installs
/// (<see cref="AcquireSchemaLockHandler.OutboxLockKey"/>).
/// </summary>
internal sealed class AcquireSchemaLockCommand
{
    public readonly DbTransaction Transaction;
    public readonly string Key;

    public AcquireSchemaLockCommand(DbTransaction Transaction, string Key)
    {
        this.Transaction = Transaction;
        this.Key = Key;
    }
}

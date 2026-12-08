using System.Data.Common;

namespace Acta;

/// <summary>The migration transaction the history table is created in.</summary>
internal sealed class EnsureMigrationsCommand
{
    public readonly DbTransaction Transaction;

    public EnsureMigrationsCommand(DbTransaction Transaction)
    {
        this.Transaction = Transaction;
    }
}

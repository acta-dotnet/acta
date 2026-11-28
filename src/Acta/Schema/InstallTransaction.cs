using System.Data;
using System.Data.Common;

namespace Acta;

/// <summary>
/// How an install's one transaction runs: the level it begins at, what the provider runs first inside it, and whether it
/// commits as a statement under <see cref="SchemaMigrations.CommandTimeoutSeconds"/> rather than through the driver.
/// </summary>
internal sealed record InstallTransaction(
    IsolationLevel Isolation,
    Func<DbTransaction, CancellationToken, Task>? PrepareAsync,
    bool CommitAsStatement
)
{
    /// <summary>SQL Server's and SQLite's: the default level, nothing first, and the driver's commit.</summary>
    public static readonly InstallTransaction Plain = new(IsolationLevel.Unspecified, PrepareAsync: null, CommitAsStatement: false);
}

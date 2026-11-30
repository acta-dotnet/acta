using System.Data;
using System.Data.Common;

namespace Acta;

/// <summary>
/// How an install's one transaction runs: the level it begins at, what the provider runs first inside it, whether it
/// commits as a statement under <see cref="SchemaMigrations.CommandTimeoutSeconds"/> rather than through the driver, and
/// whether DDL postconditions must be verified after commit (CockroachDB materializes deferred schema mutations at commit).
/// </summary>
internal sealed record InstallTransaction(
    IsolationLevel Isolation,
    Func<DbTransaction, CancellationToken, Task>? PrepareAsync,
    bool CommitAsStatement,
    bool VerifyAfterCommit = false
)
{
    /// <summary>SQL Server's and SQLite's: the default level, nothing first, and the driver's commit.</summary>
    public static readonly InstallTransaction Plain = new(IsolationLevel.Unspecified, PrepareAsync: null, CommitAsStatement: false);
}

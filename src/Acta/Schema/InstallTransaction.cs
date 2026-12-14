using System.Data;
using System.Data.Common;

namespace Acta;

/// <summary>
/// How an install's one transaction runs: the level it begins at, what the provider runs first inside it, how it
/// creates a missing schema under the installer lock where the history table's statement does not, what it runs
/// last when the install applied a migration (given the schema name), whether it commits as a statement under
/// <see cref="SchemaMigrations.CommandTimeoutSeconds"/> rather than through the driver, and whether DDL postconditions
/// must be verified after commit (CockroachDB materializes deferred schema mutations at commit).
/// </summary>
internal sealed class InstallTransaction
{
    public readonly IsolationLevel Isolation;
    public readonly Func<DbTransaction, CancellationToken, Task>? PrepareAsync;
    public readonly Func<DbTransaction, string, CancellationToken, Task>? CreateSchemaAsync;
    public readonly Func<string, CancellationToken, Task>? FinishAsync;
    public readonly bool CommitAsStatement;
    public readonly bool VerifyAfterCommit;

    public InstallTransaction(
        IsolationLevel Isolation,
        Func<DbTransaction, CancellationToken, Task>? PrepareAsync,
        bool CommitAsStatement,
        bool VerifyAfterCommit = false,
        Func<DbTransaction, string, CancellationToken, Task>? CreateSchemaAsync = null,
        Func<string, CancellationToken, Task>? FinishAsync = null
    )
    {
        this.Isolation = Isolation;
        this.PrepareAsync = PrepareAsync;
        this.CreateSchemaAsync = CreateSchemaAsync;
        this.FinishAsync = FinishAsync;
        this.CommitAsStatement = CommitAsStatement;
        this.VerifyAfterCommit = VerifyAfterCommit;
    }

    /// <summary>SQL Server's and SQLite's: the default level, nothing first, and the driver's commit.</summary>
    public static readonly InstallTransaction Plain = new(IsolationLevel.Unspecified, PrepareAsync: null, CommitAsStatement: false);
}

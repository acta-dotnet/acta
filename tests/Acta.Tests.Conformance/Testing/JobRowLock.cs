using System.Data.Common;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Update-locks one job's row of <c>jobs</c> or <c>jobs_state</c> in a spec's own transaction, as an operation that
/// holds the row would, so a lock-order spec can stand in for that operation. Server providers only.
/// </summary>
internal static class JobRowLock
{
    /// <summary>Takes the lock; with <paramref name="noWait"/> a row another transaction holds is an error instead of a wait.</summary>
    public static async Task TakeAsync(
        IDbSession db,
        DbTransaction transaction,
        string table,
        long jobId,
        bool noWait,
        CancellationToken ct
    )
    {
        await using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            db.Provider == DbProvider.SqlServer
                ? $"SELECT job_id FROM {db.Qualify(table)} WITH (UPDLOCK, ROWLOCK{(noWait ? ", NOWAIT" : "")}) WHERE job_id = {jobId}"
                : $"SELECT job_id FROM {db.Qualify(table)} WHERE job_id = {jobId} FOR UPDATE{(noWait ? " NOWAIT" : "")}";
        Assert.Equal(jobId, (long)(await cmd.ExecuteScalarAsync(ct))!);
    }
}

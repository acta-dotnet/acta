using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Acta.Verify;

/// <summary>
/// Holds the first matching store write at the effects barrier and optionally loses its reply. With a job id, only a
/// completion batch that carries that job matches, so a system job's completion cannot take the injection, and the
/// next completion after a lost reply whose answer names the job is recorded with the action the database answered.
/// </summary>
internal sealed record StoreInjection(string Operation, string Boundary, bool LoseReply = false, long? JobId = null);

/// <summary>The store session of a worker the harness watches: it holds an injection's write, reports reclaim calls, or both.</summary>
internal sealed class InstrumentedSession(IDbSession inner, StoreInjection? injection, EffectClient effects, bool reportReclaims)
    : IDbSession
{
    private int _fired;
    private int _repeated;
    public DbProvider Provider => inner.Provider;
    public ISqlDialect Dialect => inner.Dialect;
    public string Schema => inner.Schema;
    public string? LedgerName => inner.LedgerName;

    public Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => inner.OpenConnectionAsync(ct);

    public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => inner.BeginStepTransactionAsync(ct);

    public Task CommitStepTransactionAsync(DbTransaction transaction) => inner.CommitStepTransactionAsync(transaction);

    public Task<T> QueryAsync<T>(
        string stem,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct
    ) => inner.QueryAsync(stem, bind, read, ct);

    public async Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
    {
        if (reportReclaims && command.Operation == "ReclaimStuckJobs")
        {
            return await ReportReclaimAsync(command, bind, mapRow, ct);
        }
        if (injection is null || command.Operation != injection.Operation)
        {
            return await inner.ExecuteAsync(command, bind, mapRow, ct);
        }

        var sent = false;
        var rows = await inner.ExecuteAsync(
            command,
            bound =>
            {
                bind(bound);
                sent = injection.JobId is { } id && Carries(bound, id);
            },
            mapRow,
            ct
        );
        var answer = injection.JobId is { } jobId ? rows.OfType<CompleteExecutionsRow>().FirstOrDefault(c => c.JobId == jobId) : null;
        if ((injection.JobId is null || sent || answer is not null) && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            await effects.CallAsync("barrier", "root", injection.Boundary, false, 0, ct);
            if (injection.LoseReply)
            {
                throw new TimeoutException("Instrumented committed reply loss.");
            }
        }
        else if (answer is not null && injection.LoseReply && Interlocked.CompareExchange(ref _repeated, 1, 0) == 0)
        {
            // The first call after the lost reply that carries the job again: the worker repeated its completion, and
            // what the database answered is recorded under the boundary's name for the case to read.
            await effects.CallAsync("barrier", "root", $"{injection.Boundary}-repeated-{answer.Action}", false, 0, ct);
        }
        return rows;
    }

    /// <summary>
    /// Runs a reclaim call and writes what it answered to standard output for the harness that owns this worker: the
    /// row the call was bound to read on past, and the counts and next row the handler folds from the rows it returned.
    /// </summary>
    private async Task<IReadOnlyList<T>> ReportReclaimAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
    {
        var afterWorker = 0;
        var afterJob = 0L;
        var rows = await inner.ExecuteAsync(
            command,
            bound =>
            {
                bind(bound);
                afterWorker = Convert.ToInt32(
                    Bound(bound, ActaSchema.Sql.ReclaimAfterWorkerId.ParameterName),
                    CultureInfo.InvariantCulture
                );
                afterJob = Convert.ToInt64(Bound(bound, ActaSchema.Sql.ReclaimAfterJobId.ParameterName), CultureInfo.InvariantCulture);
            },
            mapRow,
            ct
        );
        var answer = ReclaimStuckJobsHandler.Map([.. rows.OfType<ReclaimStuckJobsRow>()]);
        var call = new ReclaimCall(
            afterWorker,
            afterJob,
            answer.Reclaimed,
            answer.RepairedLanes,
            answer.Next?.WorkerId,
            answer.Next?.JobId
        );
        Console.WriteLine(call.Line());
        return rows;
    }

    private static object? Bound(DbCommand command, string name) =>
        command.Parameters.Cast<DbParameter>().Single(p => p.ParameterName.TrimStart('@') == name).Value;

    /// <summary>
    /// Whether a bound completion batch carries the job: PostgreSQL binds the job ids as an array and SQL Server as the
    /// first column of its table parameter. Their answer to a plain batch names only the completions that did not
    /// land, so it cannot say; SQLite binds JSON and answers every completion.
    /// </summary>
    private static bool Carries(DbCommand command, long jobId) =>
        command
            .Parameters.Cast<DbParameter>()
            .Any(p =>
                p.Value switch
                {
                    long[] jobIds => p.ParameterName.TrimStart('@') == "p_job_ids" && jobIds.Contains(jobId),
                    IEnumerable<IDataRecord> batch => batch.Any(record => record.GetInt64(0) == jobId),
                    _ => false,
                }
            );

    public Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) => inner.ExecuteInTransactionAsync(transaction, command, bind, mapRow, ct);

    public async Task<T?> ExecuteSingleAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
        where T : class
    {
        var row = await inner.ExecuteSingleAsync(command, bind, mapRow, ct);
        if (injection is not null && command.Operation == injection.Operation && Interlocked.CompareExchange(ref _fired, 1, 0) == 0)
        {
            await effects.CallAsync("barrier", "root", injection.Boundary, false, 0, ct);
            if (injection.LoseReply)
            {
                throw new TimeoutException("Instrumented committed reply loss.");
            }
        }
        return row;
    }

    public Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) => inner.ExecuteAsync(command, bind, ct);

    public Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) => inner.RunInTransactionAsync(action, commit, ct);

    public Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        inner.RunWithRetryAsync(action, ct);
}

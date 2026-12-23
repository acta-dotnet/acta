using System.Collections.Concurrent;
using System.Data.Common;
using Acta;

namespace TestJobs;

/// <summary>
/// Input of the database step probe: the business table its body writes <paramref name="Marker"/> into, and what
/// happens after that write, one of the names on <see cref="DbStepProbes"/>.
/// </summary>
public sealed record DbStepRun(string Table, string Marker, string Then = "");

/// <summary>Input of the probe whose body writes <paramref name="Marker"/> and returns what cannot be serialized.</summary>
public sealed record DbStepUnstorable(string Table, string Marker);

/// <summary>
/// Database-step probe handlers. The body of the one step writes a marker row into the spec's business table on the
/// step's transaction, then does what the input names, so a spec reads which of the row, the step's record and an
/// enqueued job were stored together.
/// </summary>
public sealed class DbStepProbes(IJobs jobs)
{
    public const string Step = "save";

    /// <summary>The body returns before it reads the step's transaction.</summary>
    public const string NoAsk = "no-ask";

    /// <summary>The body enqueues an add-numbers job keyed by the marker on the step's transaction, and its first run then throws.</summary>
    public const string EnqueueThrowOnce = "enqueue-throw-once";

    /// <summary>The body enqueues a child of the running job on the step's transaction.</summary>
    public const string EnqueueChild = "enqueue-child";

    /// <summary>The body sets a variable on the job's context.</summary>
    public const string ContextCall = "context-call";

    public const string Commit = "commit";
    public const string Rollback = "rollback";
    public const string Dispose = "dispose";

    /// <summary>The body disposes the step's transaction and its connection, then awaits what <see cref="AfterDisposal"/> set.</summary>
    public const string DisposeBoth = "dispose-both";

    /// <summary>The body waits on its token, holding its transaction open.</summary>
    public const string Hold = "hold";

    /// <summary>The first run of the body waits, its transaction open, until <see cref="Release"/>.</summary>
    public const string HoldOnce = "hold-once";

    /// <summary>The handler waits for the signal "proceed" after the step.</summary>
    public const string Replay = "replay";

    /// <summary>The handler calls the step again when the call fails on the database.</summary>
    public const string CallAgain = "call-again";

    /// <summary>The handler calls the step a second time once the first call returned.</summary>
    public const string Twice = "twice";

    /// <summary>The handler catches a commit whose outcome is unknown, sets <see cref="AfterUnknownVariable"/> and returns.</summary>
    public const string CatchUnknown = "catch-unknown";

    /// <summary>The variable <see cref="ContextCall"/> tries to set.</summary>
    public const string InsideVariable = "inside";

    public const string AfterUnknownVariable = "after-unknown";

    private static readonly ConcurrentDictionary<long, ConcurrentQueue<string>> s_keys = new();
    private static readonly ConcurrentDictionary<long, TaskCompletionSource> s_holding = new();
    private static readonly ConcurrentDictionary<long, TaskCompletionSource> s_released = new();
    private static readonly ConcurrentDictionary<long, Func<DbTransaction, Task>> s_afterDisposal = new();

    /// <summary>The step's idempotency key as each run of the job's body read it, in order.</summary>
    public static IReadOnlyCollection<string> KeysOf(long jobId) => s_keys.GetOrAdd(jobId, static _ => new ConcurrentQueue<string>());

    /// <summary>Completes once the job's body holds its transaction open with the marker row written.</summary>
    public static Task Holding(long jobId) => HoldingSource(jobId).Task;

    /// <summary>What the job's body awaits, given its transaction, once <see cref="DisposeBoth"/> has disposed it and its connection.</summary>
    public static void AfterDisposal(long jobId, Func<DbTransaction, Task> then) => s_afterDisposal[jobId] = then;

    /// <summary>Lets the body <see cref="HoldOnce"/> holds go on to its record.</summary>
    public static void Release(long jobId) => ReleasedSource(jobId).TrySetResult();

    private static TaskCompletionSource HoldingSource(long jobId) =>
        s_holding.GetOrAdd(jobId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static TaskCompletionSource ReleasedSource(long jobId) =>
        s_released.GetOrAdd(jobId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    [Job("job-db-step", MaxAttempts = 2, Backoff = "0s")]
    public async Task<string> Run(DbStepRun run, JobContext ctx, CancellationToken ct)
    {
        string saved;
        try
        {
            saved = await RunStepAsync(run, ctx, ct);
        }
        catch (DbException) when (run.Then == CallAgain)
        {
            saved = await RunStepAsync(run, ctx, ct);
        }
        catch (OutcomeUnknownException) when (run.Then == CatchUnknown)
        {
            // The handler swallows the unknown commit and goes on. Its context refuses, and the attempt still ends.
            try
            {
                await ctx.SetVariableAsync(AfterUnknownVariable, true);
            }
            catch (OutcomeUnknownException) { }

            return "caught";
        }

        if (run.Then == Twice)
        {
            saved = await RunStepAsync(run, ctx, ct);
        }

        if (run.Then == Replay)
        {
            await ctx.WaitSignalAsync("proceed");
        }

        return saved;
    }

    private Task<string> RunStepAsync(DbStepRun run, JobContext ctx, CancellationToken ct) => ctx.RunDbStepAsync(Step, async step =>
        {
            var keys = s_keys.GetOrAdd(ctx.JobId, static _ => new ConcurrentQueue<string>());
            keys.Enqueue(step.IdempotencyKey);
            if (run.Then == NoAsk)
            {
                return run.Marker;
            }

            await InsertMarkerAsync(step, run.Table, run.Marker, ct);
            switch (run.Then)
            {
                case EnqueueThrowOnce:
                    await jobs.EnqueueAsync(step.Transaction, new AddNumbers(2, 3), o => o.IdempotencyKey(run.Marker), ct);
                    if (keys.Count == 1)
                    {
                        throw new InvalidOperationException("The first run of the body throws after its writes.");
                    }
                    break;
                case EnqueueChild:
                    await jobs.EnqueueAsync(step.Transaction, new AddNumbers(2, 3), o => o.ParentJobId(ctx.JobId), ct);
                    break;
                case ContextCall:
                    await ctx.SetVariableAsync(InsideVariable, true);
                    break;
                case Commit:
                    await step.Transaction.CommitAsync(ct);
                    break;
                case Rollback:
                    await step.Transaction.RollbackAsync(ct);
                    break;
                case Dispose:
                    await step.Transaction.DisposeAsync();
                    break;
                case DisposeBoth:
                {
                    var transaction = step.Transaction;
                    await transaction.DisposeAsync();
                    await step.Connection.DisposeAsync();
                    if (s_afterDisposal.TryRemove(ctx.JobId, out var then))
                    {
                        await then(transaction);
                    }
                    break;
                }
                case Hold:
                    HoldingSource(ctx.JobId).TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                case HoldOnce when keys.Count == 1:
                    HoldingSource(ctx.JobId).TrySetResult();
                    await ReleasedSource(ctx.JobId).Task;
                    break;
            }

            return run.Marker;
        });

    // A body that writes its marker row and returns what cannot be serialized. The default budget has attempts left.
    [Job("job-db-step-unserializable")]
    public static async Task<long> Unserializable(DbStepUnstorable run, JobContext ctx, CancellationToken ct) =>
        (await ctx.RunDbStepAsync(Step, async step =>
            {
                await InsertMarkerAsync(step, run.Table, run.Marker, ct);
                return new UnserializableOutput(ctx.JobId);
            })).Value;

    private static async Task InsertMarkerAsync(DbStepContext step, string table, string marker, CancellationToken ct)
    {
        await using var insert = step.Connection.CreateCommand();
        insert.Transaction = step.Transaction;
        insert.CommandText = $"INSERT INTO {table} (marker) VALUES (@marker)";
        var value = insert.CreateParameter();
        value.ParameterName = "@marker";
        value.Value = marker;
        insert.Parameters.Add(value);
        await insert.ExecuteNonQueryAsync(ct);
    }
}

using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Acta;

namespace TestJobs;

/// <summary>
/// The marker identifies this job's business row and any job it enqueues. <paramref name="Then"/> selects the probe.
/// <paramref name="Outer"/> runs the step inside the body of another step, an at-most-once one when true.
/// </summary>
public sealed record StepTransactionRun(
    string Table,
    string Marker,
    string Then = "",
    bool AtMostOnce = false,
    bool RecordStart = false,
    bool? Outer = null
);

/// <summary>Input of the probe whose body writes <paramref name="Marker"/> and returns what cannot be serialized.</summary>
public sealed record StepUnstorable(string Table, string Marker);

/// <summary>
/// The step writes a marker row into the spec's business table on the
/// step's transaction, then does what the input names, so a spec reads which of the row, the step's record and an
/// enqueued job were stored together.
/// </summary>
public sealed class StepTransactionProbes(IJobs jobs)
{
    public const string Step = "save";

    /// <summary>The step whose body runs <see cref="Step"/> when the input asks for one around it.</summary>
    public const string OuterStep = "outer";

    /// <summary>The body returns before it asks for the step's transaction.</summary>
    public const string NoAsk = "no-ask";

    /// <summary>The body waits until <see cref="Release"/> before it asks for the step's transaction, as a call to another system does.</summary>
    public const string HoldBeforeAsk = "hold-before-ask";

    public const string WaitBeforeAsk = "wait-before-ask";
    public const string EnqueueBeforeAsk = "enqueue-before-ask";
    public const string CheckContext = "check-context";

    /// <summary>The body enqueues an add-numbers job keyed by the marker, as a request through <c>step.EnqueueAsync</c>, and its first run then throws.</summary>
    public const string EnqueueThrowOnce = "enqueue-throw-once";

    /// <summary>The body enqueues a child of the running job on the step's transaction.</summary>
    public const string EnqueueChild = "enqueue-child";

    /// <summary>The body enqueues an add-numbers job keyed by the marker with no transaction.</summary>
    public const string EnqueueApart = "enqueue-apart";

    /// <summary>The body sets a variable on the job's context.</summary>
    public const string ContextCall = "context-call";

    /// <summary>The body sets a variable on the job's context, catches the refusal and returns.</summary>
    public const string ContextCallCaught = "context-call-caught";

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

    /// <summary>The handler runs the step inside another step's body, which catches a commit whose outcome is unknown and returns.</summary>
    public const string InsideCaught = "inside-caught";

    /// <summary>The body takes a number of the sequence the marker names and does nothing else; the handler then waits for "proceed".</summary>
    public const string TakeNumber = "take-number";

    /// <summary>The body takes a number, and its first run then throws.</summary>
    public const string TakeNumberThrowOnce = "take-number-throw-once";

    /// <summary>The first run of the body waits with its number taken until <see cref="Release"/>.</summary>
    public const string TakeNumberHoldOnce = "take-number-hold-once";

    /// <summary>The body takes its number through <see cref="IJobs.Sequences"/> with no transaction.</summary>
    public const string TakeNumberApart = "take-number-apart";

    /// <summary>
    /// The body runs side by side an enqueue of the step's, one and a batch of two through <see cref="IJobs"/> on the
    /// step's transaction, and a take of the sequence the marker names. The jobs are keyed by the marker and a letter.
    /// </summary>
    public const string WritesSideBySide = "writes-side-by-side";

    /// <summary>The body enqueues through <see cref="IJobs"/> on the step's transaction, keyed by the marker, and returns without awaiting it.</summary>
    public const string EnqueueUnawaited = "enqueue-unawaited";

    public const string DiscardHelper = "discard-helper";
    public const string InvalidOptions = "invalid-options";
    public const string InvalidExplicitOptions = "invalid-explicit-options";
    public const string InvalidBatch = "invalid-batch";
    public const string InvalidRequest = "invalid-request";
    public const string InvalidSequence = "invalid-sequence";
    public const string InvalidExplicitSequence = "invalid-explicit-sequence";

    /// <summary>The variable <see cref="ContextCall"/> tries to set.</summary>
    public const string InsideVariable = "inside";
    public const string BeforeVariable = "before";

    public const string AfterUnknownVariable = "after-unknown";

    private static readonly ConcurrentDictionary<long, ConcurrentQueue<string>> s_keys = new();
    private static readonly ConcurrentDictionary<long, TaskCompletionSource> s_holding = new();
    private static readonly ConcurrentDictionary<long, TaskCompletionSource> s_released = new();
    private static readonly ConcurrentDictionary<long, Func<DbTransaction, Task>> s_afterDisposal = new();
    private static readonly ConcurrentDictionary<long, int> s_outerRuns = new();

    /// <summary>How often the body of <see cref="OuterStep"/> ran for the job.</summary>
    public static int OuterRunsOf(long jobId) => s_outerRuns.GetValueOrDefault(jobId);

    /// <summary>The step's idempotency key as each run of the job's body read it, in order.</summary>
    public static IReadOnlyCollection<string> KeysOf(long jobId) => s_keys.GetOrAdd(jobId, static _ => new ConcurrentQueue<string>());

    private static readonly ConcurrentDictionary<long, IReadOnlyList<string>> s_openCalls = new();

    public static IReadOnlyList<string> OpenCallsOf(long jobId) => s_openCalls[jobId];

    public static IReadOnlyList<MethodInfo> JobOperations { get; } =
    [
        .. typeof(JobContext)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.Name != nameof(JobContext.EndsJob)),
    ];

    /// <summary>Use invalid arguments so a call that validates before refusing shows up too.</summary>
    public static async Task<IReadOnlyList<string>> CheckCallsAsync(JobContext ctx)
    {
        var open = new List<string>();
        foreach (var declared in JobOperations)
        {
            var call = declared.IsGenericMethodDefinition
                ? declared.MakeGenericMethod([.. declared.GetGenericArguments().Select(_ => typeof(string))])
                : declared;
            var arguments = call.GetParameters()
                .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                .ToArray();

            Exception? thrown = null;
            try
            {
                if (call.Invoke(ctx, arguments) is Task task)
                {
                    await task;
                }
            }
            catch (TargetInvocationException ex)
            {
                thrown = ex.InnerException;
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            var refusal = $"{declared.Name} inside step '{Step}' is refused";
            if (thrown is not InvalidOperationException || !thrown.Message.StartsWith(refusal, StringComparison.Ordinal))
            {
                open.Add($"{declared}: {thrown?.GetType().Name ?? "ran"}");
            }
        }
        return open;
    }

    /// <summary>Completes when the body reaches the gate its probe names.</summary>
    public static Task Holding(long jobId) => HoldingSource(jobId).Task;

    /// <summary>What the job's body awaits, given its transaction, once <see cref="DisposeBoth"/> has disposed it and its connection.</summary>
    public static void AfterDisposal(long jobId, Func<DbTransaction, Task> then) => s_afterDisposal[jobId] = then;

    /// <summary>Lets the body <see cref="HoldOnce"/> holds go on to its record.</summary>
    public static void Release(long jobId) => ReleasedSource(jobId).TrySetResult();

    private static TaskCompletionSource HoldingSource(long jobId) =>
        s_holding.GetOrAdd(jobId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    private static TaskCompletionSource ReleasedSource(long jobId) =>
        s_released.GetOrAdd(jobId, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    [Job("job-step-transaction", MaxAttempts = 2, Backoff = "0s")]
    public async Task<string> Run(StepTransactionRun run, JobContext ctx, CancellationToken ct)
    {
        if (run.Then == InsideCaught)
        {
            return await ctx.RunStepAsync(OuterStep, async () =>
            {
                try
                {
                    return await RunStepAsync(run, ctx, ct);
                }
                catch (OutcomeUnknownException)
                {
                    return "caught";
                }
            });
        }

        if (run.Outer is { } outerAtMostOnce)
        {
            return await ctx.RunStepAsync(
                OuterStep,
                () =>
                {
                    s_outerRuns.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
                    return RunStepAsync(run, ctx, ct);
                },
                atMostOnce: outerAtMostOnce
            );
        }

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

        if (run.Then is Replay or TakeNumber)
        {
            await ctx.WaitSignalAsync("proceed");
        }

        return saved;
    }

    private Task<string> RunStepAsync(StepTransactionRun run, JobContext ctx, CancellationToken ct)
    {
        return ctx.RunStepAsync(Step, Body, run.AtMostOnce, run.RecordStart);

        async Task<string> Body(StepContext step)
        {
            var keys = s_keys.GetOrAdd(ctx.JobId, static _ => new ConcurrentQueue<string>());
            keys.Enqueue(step.IdempotencyKey);
            if (run.Then == NoAsk)
            {
                return run.Marker;
            }

            if (run.Then is TakeNumber or TakeNumberThrowOnce or TakeNumberHoldOnce or TakeNumberApart)
            {
                return await TakeNumberAsync(step, run, ctx.JobId, first: keys.Count == 1, ct);
            }

            if (run.Then == DiscardHelper)
            {
                Task SendAsync() => step.EnqueueAsync(new AddNumbers(1, 2), o => o.IdempotencyKey(run.Marker));
                _ = SendAsync();
                HoldingSource(ctx.JobId).TrySetResult();
                return run.Marker;
            }

            if (run.Then == HoldBeforeAsk)
            {
                HoldingSource(ctx.JobId).TrySetResult();
                await ReleasedSource(ctx.JobId).Task;
            }

            if (run.Then == WaitBeforeAsk)
            {
                await ctx.WaitSignalAsync("proceed");
            }

            if (run.Then == EnqueueBeforeAsk)
            {
                await jobs.EnqueueAsync(new AddNumbers(2, 3), o => o.IdempotencyKey(run.Marker), ct);
            }

            if (run.Then is ContextCall or ContextCallCaught)
            {
                await ctx.SetVariableAsync(BeforeVariable, true);
            }

            await InsertMarkerAsync(step, run.Table, run.Marker, ct);
            var connection = await step.GetDbConnectionAsync();
            var transaction = await step.GetDbTransactionAsync();
            switch (run.Then)
            {
                case CheckContext:
                    s_openCalls[ctx.JobId] = await CheckCallsAsync(ctx);
                    break;
                case EnqueueThrowOnce:
                    await step.EnqueueAsync(jobs.CreateRequest(new AddNumbers(2, 3), o => o.IdempotencyKey(run.Marker)));
                    if (keys.Count == 1)
                    {
                        throw new InvalidOperationException("The first run of the body throws after its writes.");
                    }
                    break;
                case WritesSideBySide:
                    await Task.WhenAll(
                        step.EnqueueAsync(new AddNumbers(1, 1), o => o.IdempotencyKey(run.Marker + "-a")),
                        jobs.EnqueueAsync(transaction, new AddNumbers(1, 2), o => o.IdempotencyKey(run.Marker + "-b"), ct),
                        jobs.EnqueueJobsAsync(
                            transaction,
                            [
                                jobs.CreateRequest(new AddNumbers(1, 3), o => o.IdempotencyKey(run.Marker + "-c")),
                                jobs.CreateRequest(new AddNumbers(1, 4), o => o.IdempotencyKey(run.Marker + "-d")),
                            ],
                            ct
                        ),
                        step.NextSequenceAsync(run.Marker),
                        jobs.Sequences.NextAsync(transaction, run.Marker, ct)
                    );
                    break;
                case InvalidOptions
                or InvalidExplicitOptions
                or InvalidBatch
                or InvalidRequest
                or InvalidSequence
                or InvalidExplicitSequence:
                    await step.NextSequenceAsync(run.Marker);
                    try
                    {
                        var input = new AddNumbers(2, 3);
                        var bad = jobs.CreateRequest(input) with { IdempotencyKey = " " };
                        switch (run.Then)
                        {
                            case InvalidOptions:
                                await step.EnqueueAsync(input, o => o.IdempotencyKey(" "));
                                break;
                            case InvalidExplicitOptions:
                                await jobs.EnqueueAsync(transaction, input, o => o.IdempotencyKey(" "), ct);
                                break;
                            case InvalidBatch:
                                await jobs.EnqueueJobsAsync(transaction, [jobs.CreateRequest(input), bad], ct);
                                break;
                            case InvalidRequest:
                                await step.EnqueueAsync(bad);
                                break;
                            case InvalidSequence:
                                await step.NextSequenceAsync("bad/name");
                                break;
                            case InvalidExplicitSequence:
                                await jobs.Sequences.NextAsync(transaction, "bad/name", ct);
                                break;
                        }
                        throw new InvalidOperationException("The invalid call succeeded.");
                    }
                    catch (ArgumentException) { }
                    break;
                case EnqueueUnawaited:
                    _ = jobs.EnqueueAsync(transaction, new AddNumbers(2, 3), o => o.IdempotencyKey(run.Marker), ct);
                    break;
                case EnqueueChild:
                    await jobs.EnqueueAsync(transaction, new AddNumbers(2, 3), o => o.ParentJobId(ctx.JobId), ct);
                    break;
                case EnqueueApart:
                    await jobs.EnqueueAsync(new AddNumbers(2, 3), o => o.IdempotencyKey(run.Marker), ct);
                    break;
                case ContextCall:
                    await ctx.SetVariableAsync(InsideVariable, true);
                    break;
                case ContextCallCaught:
                    try
                    {
                        await ctx.SetVariableAsync(InsideVariable, true);
                    }
                    catch (InvalidOperationException) { }
                    break;
                case Commit:
                    await transaction.CommitAsync(ct);
                    break;
                case Rollback:
                    await transaction.RollbackAsync(ct);
                    break;
                case Dispose:
                    await transaction.DisposeAsync();
                    break;
                case DisposeBoth:
                {
                    await transaction.DisposeAsync();
                    await connection.DisposeAsync();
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
        }
    }

    private async Task<string> TakeNumberAsync(StepContext step, StepTransactionRun run, long jobId, bool first, CancellationToken ct)
    {
        if (run.Then == TakeNumberApart)
        {
            await step.GetDbTransactionAsync();
        }
        var number =
            run.Then == TakeNumberApart ? await jobs.Sequences.NextAsync(run.Marker, ct) : await step.NextSequenceAsync(run.Marker);
        if (first && run.Then == TakeNumberThrowOnce)
        {
            throw new InvalidOperationException("The first run of the body throws after its take.");
        }

        if (first && run.Then == TakeNumberHoldOnce)
        {
            HoldingSource(jobId).TrySetResult();
            await ReleasedSource(jobId).Task;
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    // A body that writes its marker row and returns what cannot be serialized. The default budget has attempts left.
    [Job("job-step-transaction-unserializable")]
    public static async Task<long> Unserializable(StepUnstorable run, JobContext ctx, CancellationToken ct) =>
        (await ctx.RunStepAsync(Step, async step =>
            {
                await InsertMarkerAsync(step, run.Table, run.Marker, ct);
                return new UnserializableOutput(ctx.JobId);
            })).Value;

    private static async Task InsertMarkerAsync(StepContext step, string table, string marker, CancellationToken ct)
    {
        var connection = await step.GetDbConnectionAsync();
        await using var insert = connection.CreateCommand();
        insert.Transaction = await step.GetDbTransactionAsync();
        insert.CommandText = $"INSERT INTO {table} (marker) VALUES (@marker)";
        var value = insert.CreateParameter();
        value.ParameterName = "@marker";
        value.Value = marker;
        insert.Parameters.Add(value);
        await insert.ExecuteNonQueryAsync(ct);
    }
}

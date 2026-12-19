using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// A call on the context takes no token: Acta tells a cancellation from a business failure by the attempt's token, so a
/// cancel of the attempt passes through with nothing recorded, and a body that ends on a token of its own has failed.
/// A body that returns has had its effect, so its step is recorded even when the attempt was cancelled meanwhile.
/// </summary>
public sealed class RuntimeJobContextCancellationTests
{
    [Fact]
    public async Task A_cancel_of_the_attempt_passes_through_an_at_most_once_step_with_no_completion_recorded()
    {
        var db = StepSession();
        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token);
        var entered = false;

        // At most once, so a cancel taken for a business failure would be recorded: the completion below would be there.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ctx.RunStepAsync(
                "cancelled-step",
                async step =>
                {
                    entered = true;
                    await attempt.CancelAsync();
                    attempt.Token.ThrowIfCancellationRequested();
                },
                atMostOnce: true
            )
        );

        Assert.True(entered);
        Assert.DoesNotContain(db.Calls, call => call.Stem == "RecordJobStep");
    }

    [Fact]
    public async Task A_body_that_ends_on_a_token_of_its_own_fails_an_at_most_once_step_and_records_the_failure()
    {
        var db = StepSession();
        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token);
        using var own = new CancellationTokenSource();

        var failed = await Assert.ThrowsAsync<StepFailedException>(() =>
            ctx.RunStepAsync(
                "own-token-step",
                async step =>
                {
                    await own.CancelAsync();
                    own.Token.ThrowIfCancellationRequested();
                },
                atMostOnce: true
            )
        );

        Assert.IsType<OperationCanceledException>(failed.InnerException);
        Assert.False(attempt.IsCancellationRequested);
        var completion = Assert.Single(db.Calls, call => call.Stem == "RecordJobStep");
        Assert.False(completion.Get(ActaSchema.Sql.StepSucceeded));
    }

    [Fact]
    public async Task A_body_that_ends_after_the_attempt_was_cancelled_still_records_its_step()
    {
        // The session refuses a call under a cancelled token, as a provider does.
        var db = new ScriptedSession(
            (call, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<object?>(
                    call.Stem switch
                    {
                        "StartJobStep" => new StartJobStepResponse(
                            StartJobStepOutcomeCode.Invoke,
                            Version: 1,
                            ResultFormatId: 0,
                            Result: null,
                            FailureMessage: null,
                            StartedExecutionNumber: 1
                        ),
                        "RecordJobStep" => new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded),
                        _ => throw new NotSupportedException(call.Stem),
                    }
                );
            }
        );
        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token);

        await ctx.RunStepAsync("late-step", step => attempt.CancelAsync(), atMostOnce: true);

        var completion = Assert.Single(db.Calls, call => call.Stem == "RecordJobStep");
        Assert.True(completion.Get(ActaSchema.Sql.StepSucceeded));

        using var failing = new CancellationTokenSource();
        await Assert.ThrowsAsync<StepFailedException>(() =>
            Context(db, failing.Token)
                .RunStepAsync(
                    "late-failure",
                    async step =>
                    {
                        await failing.CancelAsync();
                        throw new InvalidOperationException("declined");
                    },
                    atMostOnce: true
                )
        );

        Assert.False(db.Calls.Last(call => call.Stem == "RecordJobStep").Get(ActaSchema.Sql.StepSucceeded));
    }

    [Fact]
    public async Task GetOrSetVariableAsync_stores_nothing_when_the_factory_ends_on_the_attempt_token()
    {
        // The read finds no variable, so the factory runs; a store is never reached.
        var db = new ScriptedSession(call =>
            call.Stem == "AccessJobCheckpoint" && Action(call) == AccessJobCheckpointAction.Get
                ? new AccessJobCheckpointResponse(Found: 0, ValueFormatId: null, Value: null, Version: null)
                : throw new InvalidOperationException("Only the read may run for a cancelled attempt.")
        );
        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.GetOrSetVariableAsync("seed", async () =>
            {
                await attempt.CancelAsync();
                attempt.Token.ThrowIfCancellationRequested();
                return 1;
            }));

        Assert.Equal(AccessJobCheckpointAction.Get, Action(Assert.Single(db.Calls)));
    }

    [Fact]
    public async Task Cancelled_attempt_stops_immediately_without_replaying_preloaded_steps()
    {
        var preloadCalls = 0;
        var db = new ScriptedSession(call =>
        {
            if (call.Stem == "GetJobStepState")
            {
                Interlocked.Increment(ref preloadCalls);
                return new[] { Succeeded("s1"), Succeeded("s2") };
            }
            throw new NotSupportedException(call.Stem);
        });

        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token, executionNumber: 2);

        // First step preloads and replays cleanly.
        await ctx.RunStepAsync("s1", _ => throw new InvalidOperationException("must not run"));
        Assert.Equal(1, Volatile.Read(ref preloadCalls));

        // Once the attempt token is cancelled, a subsequent preloaded step MUST throw OperationCanceledException immediately.
        await attempt.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ctx.RunStepAsync("s2", _ => throw new InvalidOperationException("must not run"))
        );
    }

    [Fact]
    public async Task Concurrent_RunStepAsync_calls_share_a_single_step_preload()
    {
        var preloadCalls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var db = new ScriptedSession(
            async (call, _) =>
            {
                if (call.Stem == "GetJobStepState")
                {
                    Interlocked.Increment(ref preloadCalls);
                    entered.TrySetResult();
                    await release.Task;
                    return Enumerable.Range(0, 20).Select(i => Succeeded($"step-{i}")).ToArray();
                }
                throw new NotSupportedException(call.Stem);
            }
        );

        var ctx = Context(db, CancellationToken.None, executionNumber: 2);
        var tasks = Enumerable
            .Range(0, 20)
            .Select(i => ctx.RunStepAsync($"step-{i}", _ => throw new InvalidOperationException("must replay")))
            .ToArray();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        release.TrySetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, Volatile.Read(ref preloadCalls));
    }

    [Fact]
    public async Task A_database_step_the_preload_left_out_for_size_replays_through_its_start_and_runs_no_body()
    {
        // The stored result is over the preload's byte budget, so the preload knows the step and carries no result.
        var db = new ScriptedSession(call =>
            call.Stem switch
            {
                "GetJobStepState" => new[] { Succeeded("save", result: new byte[RuntimeJobContext.MaxPreloadedStepBytes + 1]) },
                "StartJobStep" => new StartJobStepResponse(
                    StartJobStepOutcomeCode.ReplaySuccess,
                    Version: 1,
                    ResultFormatId: 0,
                    Result: null,
                    FailureMessage: null,
                    StartedExecutionNumber: 1
                ),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var ctx = Context(db, CancellationToken.None, executionNumber: 2);

        // The stub session begins no transaction, and the body would throw: the replay reaches neither.
        await ctx.RunDbStepAsync("save", _ => throw new InvalidOperationException("must replay"));

        Assert.Contains(db.Calls, call => call.Stem == "StartJobStep");
        Assert.DoesNotContain(db.Calls, call => call.Stem == "RecordJobStep");
    }

    [Fact]
    public async Task ResetStateAsync_prevents_in_flight_preload_from_repopulating_stale_steps()
    {
        var preloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startStepCalls = 0;

        var db = new ScriptedSession(
            async (call, _) =>
            {
                switch (call.Stem)
                {
                    case "GetJobStepState":
                        preloadStarted.TrySetResult();
                        await releasePreload.Task;
                        return new[] { Succeeded("s1") };
                    case "ResetJobState":
                        return new ResetJobStateResponse(1);
                    case "StartJobStep":
                        Interlocked.Increment(ref startStepCalls);
                        return new StartJobStepResponse(
                            StartJobStepOutcomeCode.Invoke,
                            Version: 1,
                            ResultFormatId: 0,
                            Result: null,
                            FailureMessage: null,
                            StartedExecutionNumber: 2
                        );
                    case "RecordJobStep":
                        return new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded);
                    default:
                        throw new NotSupportedException(call.Stem);
                }
            }
        );

        var ctx = Context(db, CancellationToken.None, executionNumber: 2);

        // Start a step that triggers preload and blocks in DB; call ResetStateAsync while that preload is in flight.
        var firstRun = ctx.RunStepAsync("s1", _ => Task.CompletedTask);
        await preloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await ctx.ResetStateAsync();
        releasePreload.TrySetResult();
        await firstRun.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Because ResetStateAsync bumped the preload generation, the stale preload result must NOT have populated the cache.
        var bodyRan = false;
        await ctx.RunStepAsync("s1", _ =>
        {
            bodyRan = true;
            return Task.CompletedTask;
        });

        Assert.True(bodyRan);
        Assert.True(Volatile.Read(ref startStepCalls) >= 1);
    }

    [Fact]
    public async Task Step_preload_enforces_4MiB_budget_and_falls_back_to_StartJobStep_for_overflow()
    {
        var twoMiB = new byte[2 * 1024 * 1024];
        var startStepNames = new List<string>();
        var db = new ScriptedSession(call =>
        {
            if (call.Stem == "GetJobStepState")
            {
                return new[]
                {
                    Succeeded("s1", JobPayloadFormat.Bytes.Id, twoMiB),
                    Succeeded("s2", JobPayloadFormat.Bytes.Id, twoMiB),
                    Succeeded("s3", JobPayloadFormat.Bytes.Id, twoMiB),
                };
            }
            if (call.Stem == "StartJobStep")
            {
                startStepNames.Add((string)call.Parameters["p_step_name"]!);
                return new StartJobStepResponse(
                    StartJobStepOutcomeCode.ReplaySuccess,
                    Version: 1,
                    ResultFormatId: JobPayloadFormat.Bytes.Id,
                    Result: twoMiB,
                    FailureMessage: null,
                    StartedExecutionNumber: 1
                );
            }
            throw new NotSupportedException(call.Stem);
        });

        var ctx = Context(db, CancellationToken.None, executionNumber: 2);

        // s1 and s2 fit within the 4 MiB preload budget -> replayed without StartJobStep.
        await ctx.RunStepAsync("s1", _ => throw new InvalidOperationException("must replay"));
        await ctx.RunStepAsync("s2", _ => throw new InvalidOperationException("must replay"));
        Assert.Empty(startStepNames);

        // s3 pushes cumulative bytes to 6 MiB (> 4 MiB cap) -> skipped by preload, resolved cleanly via StartJobStep.
        await ctx.RunStepAsync("s3", _ => throw new InvalidOperationException("must replay via StartJobStep"));
        Assert.Equal(["s3"], startStepNames);
    }

    [Fact]
    public async Task Async_fenced_step_preload_propagates_ExecutionFencedException_not_TaskCanceledException()
    {
        var db = new ScriptedSession(
            async (call, _) =>
            {
                if (call.Stem == "GetJobStepState")
                {
                    await Task.Yield();
                    throw new ExecutionFencedException("superseded attempt");
                }
                throw new NotSupportedException(call.Stem);
            }
        );

        var claimed = ClaimTestOps.Claimed(jobId: 42, jobRef: JobRef.New(), executionNumber: 2, createdAtUtc: DateTime.UtcNow);
        using var inFlight = new InFlightJob(claimed, leaseRunway: null, CancellationToken.None);
        var ctx = Context(db, inFlight.AttemptToken, executionNumber: 2, inFlightJob: inFlight);

        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            ctx.RunStepAsync("s1", _ => throw new InvalidOperationException("must not run"))
        );
        Assert.True(ctx.Fenced);
        Assert.True(ctx.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Synchronous_step_preload_fault_is_not_permanently_cached()
    {
        var preloadCalls = 0;
        var db = new ScriptedSession(call =>
        {
            if (call.Stem == "GetJobStepState")
            {
                if (Interlocked.Increment(ref preloadCalls) == 1)
                {
                    throw new InvalidOperationException("transient sync preload failure");
                }
                return new[] { Succeeded("s1") };
            }
            throw new NotSupportedException(call.Stem);
        });

        var ctx = Context(db, CancellationToken.None, executionNumber: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.RunStepAsync("s1", _ => throw new InvalidOperationException("must not run"))
        );

        // Next call must retry the preload rather than re-throwing the faulted task forever.
        await ctx.RunStepAsync("s1", _ => throw new InvalidOperationException("must replay after retry"));
        Assert.Equal(2, Volatile.Read(ref preloadCalls));
    }

    private static AccessJobCheckpointAction Action(BoundCall call) => (AccessJobCheckpointAction)call.Get(ActaSchema.Sql.CheckpointAction);

    [Fact]
    public async Task An_ordinary_step_no_row_holds_is_one_write_under_the_reset_count_its_key_is_made_from()
    {
        // Execution 2 of a job that reset its state once and holds no step row.
        var db = new ScriptedSession(call =>
            call.Stem switch
            {
                "GetJobStepState" => new (GetJobStepStateStep?, long)[] { (null, 1) },
                "RecordJobStep" => new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var ctx = Context(db, CancellationToken.None, executionNumber: 2);
        string? key = null;

        await ctx.RunStepAsync("charge", step =>
        {
            key = step.IdempotencyKey;
            return Task.CompletedTask;
        });

        Assert.Equal(["GetJobStepState", "RecordJobStep"], db.Calls.Select(call => call.Stem));
        var record = db.Calls[1];
        Assert.True(record.Parameters["p_version"] is null or DBNull, "a step with no start records under no version");
        Assert.Equal(1, record.Get(ActaSchema.Sql.StepResetCount));
        Assert.Equal(new StepContext("charge", ctx.JobRef, resetCount: 1, startedExecutionNumber: 0).IdempotencyKey, key);
    }

    [Fact]
    public async Task A_step_recorded_in_this_execution_is_answered_by_its_record_when_called_again()
    {
        var db = new ScriptedSession(call =>
            call.Stem switch
            {
                "RecordJobStep" => new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded),
                "StartJobStep" => new StartJobStepResponse(
                    StartJobStepOutcomeCode.ReplaySuccess,
                    Version: 0,
                    ResultFormatId: 0,
                    Result: null,
                    FailureMessage: null,
                    StartedExecutionNumber: null
                ),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var ctx = Context(db, CancellationToken.None);
        var bodies = 0;

        await ctx.RunStepAsync("charge", Body);
        await ctx.RunStepAsync("charge", Body);

        Assert.Equal(1, bodies);
        Assert.Equal(["RecordJobStep", "StartJobStep"], db.Calls.Select(call => call.Stem));

        Task Body(StepContext step)
        {
            bodies++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_row_with_no_success_sends_its_step_through_the_start_which_keeps_an_at_most_once_step_unrun()
    {
        // The handler dropped the flag of a step an earlier execution started at most once and failed.
        var db = new ScriptedSession(call =>
            call.Stem switch
            {
                "GetJobStepState" => new (GetJobStepStateStep?, long)[]
                {
                    (new GetJobStepStateStep("charge", StepStatus.Failed, 0, null), 0),
                },
                "StartJobStep" => new StartJobStepResponse(
                    StartJobStepOutcomeCode.Failed,
                    Version: 1,
                    ResultFormatId: 0,
                    Result: null,
                    FailureMessage: "declined",
                    StartedExecutionNumber: 1
                ),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var ctx = Context(db, CancellationToken.None, executionNumber: 2);

        var failed = await Assert.ThrowsAsync<StepFailedException>(() =>
            ctx.RunStepAsync("charge", _ => throw new InvalidOperationException("must not run"))
        );

        Assert.Contains("declined", failed.Message, StringComparison.Ordinal);
        Assert.Equal(["GetJobStepState", "StartJobStep"], db.Calls.Select(call => call.Stem));
    }

    [Fact]
    public async Task A_step_after_a_reset_records_under_the_count_the_reset_answered()
    {
        var db = new ScriptedSession(call =>
            call.Stem switch
            {
                "ResetJobState" => new ResetJobStateResponse(3),
                "RecordJobStep" => new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var ctx = Context(db, CancellationToken.None);
        var keys = new List<string>();

        await ctx.RunStepAsync("charge", Remember);
        await ctx.ResetStateAsync();
        await ctx.RunStepAsync("charge", Remember);

        // The reset left no step row, so the same name is one write again, under a new key.
        Assert.Equal(["RecordJobStep", "ResetJobState", "RecordJobStep"], db.Calls.Select(call => call.Stem));
        Assert.Equal([0L, 3L], [db.Calls[0].Get(ActaSchema.Sql.StepResetCount), db.Calls[2].Get(ActaSchema.Sql.StepResetCount)]);
        Assert.Equal(new StepContext("charge", ctx.JobRef, 3, 0).IdempotencyKey, keys[1]);
        Assert.NotEqual(keys[0], keys[1]);

        Task Remember(StepContext step)
        {
            keys.Add(step.IdempotencyKey);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_one_write_the_database_refuses_ends_the_attempt_as_having_lost_the_step()
    {
        var db = new ScriptedSession(call =>
            call.Stem == "RecordJobStep"
                ? new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion)
                : throw new NotSupportedException(call.Stem)
        );
        var ctx = Context(db, CancellationToken.None);

        await Assert.ThrowsAsync<StepOwnershipLostException>(() => ctx.RunStepAsync("charge", _ => Task.CompletedTask));
    }

    private static RuntimeJobContext Context(
        ScriptedSession db,
        CancellationToken attempt,
        long executionNumber = 1,
        InFlightJob? inFlightJob = null
    ) =>
        new(
            ClaimTestOps.Claimed(jobId: 42, jobRef: JobRef.New(), executionNumber: executionNumber, createdAtUtc: DateTime.UtcNow),
            jobName: "step-host",
            namespaceName: "test",
            namespaceId: 1,
            leaseTtlSeconds: 180,
            jobOperations: db.Services().GetRequiredService<JobsOperations>(),
            signals: null!,
            alerts: null!,
            executionStore: db.Services().GetRequiredService<ExecutionOperations>(),
            new ThrowingSerializerRegistry(),
            ScriptedSession.Unreachable.GetRequiredService<LocksOperations>(),
            ct: attempt,
            firing: null,
            deadlineAtUtc: null,
            inFlightJob: inFlightJob
        );

    // One row of GetJobStepState: a succeeded step of a job that never reset its state.
    private static (GetJobStepStateStep? Step, long ResetCount) Succeeded(string name, byte formatId = 0, byte[]? result = null) =>
        (new GetJobStepStateStep(name, StepStatus.Succeeded, formatId, result), 0);

    // StartJobStep yields an Invoke decision so the body runs; RecordJobStep records what the body ended in.
    private static ScriptedSession StepSession() =>
        new(call =>
            call.Stem switch
            {
                "StartJobStep" => new StartJobStepResponse(
                    StartJobStepOutcomeCode.Invoke,
                    Version: 1,
                    ResultFormatId: 0,
                    Result: null,
                    FailureMessage: null,
                    StartedExecutionNumber: 1
                ),
                "RecordJobStep" => new RecordJobStepResponse(RecordJobStepOutcomeCode.Failed),
                _ => throw new NotSupportedException(call.Stem),
            }
        );

    private sealed class ThrowingSerializerRegistry : IJobPayloadSerializerRegistry
    {
        public IJobPayloadSerializer Resolve(byte formatId) => throw new NotSupportedException();

        public bool IsRegistered(byte formatId) => false;
    }
}

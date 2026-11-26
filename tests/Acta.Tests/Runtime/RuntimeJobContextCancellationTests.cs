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
                options => options.AtMostOnce()
            )
        );

        Assert.True(entered);
        Assert.DoesNotContain(db.Calls, call => call.Stem == "CompleteJobStep");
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
                options => options.AtMostOnce()
            )
        );

        Assert.IsType<OperationCanceledException>(failed.InnerException);
        Assert.False(attempt.IsCancellationRequested);
        var completion = Assert.Single(db.Calls, call => call.Stem == "CompleteJobStep");
        Assert.False(completion.Get(ActaSchema.Sql.StepSucceeded));
    }

    [Fact]
    public async Task A_body_that_returns_after_the_attempt_was_cancelled_still_records_its_step()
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
                        "CompleteJobStep" => new CompleteJobStepResponse(CompleteJobStepOutcomeCode.Succeeded),
                        _ => throw new NotSupportedException(call.Stem),
                    }
                );
            }
        );
        using var attempt = new CancellationTokenSource();
        var ctx = Context(db, attempt.Token);

        await ctx.RunStepAsync("late-step", step => attempt.CancelAsync(), options => options.AtMostOnce());

        var completion = Assert.Single(db.Calls, call => call.Stem == "CompleteJobStep");
        Assert.True(completion.Get(ActaSchema.Sql.StepSucceeded));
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

    private static AccessJobCheckpointAction Action(BoundCall call) => (AccessJobCheckpointAction)call.Get(ActaSchema.Sql.CheckpointAction);

    private static RuntimeJobContext Context(ScriptedSession db, CancellationToken attempt) =>
        new(
            new ClaimedJob(
                JobId: 42,
                JobRef: JobRef.New(),
                DefinitionId: 1,
                TenantId: null,
                ExecutionNumber: 1,
                CorrelationKey: null,
                ConcurrencyKey: null,
                InputFormatId: 0,
                Input: ReadOnlyMemory<byte>.Empty,
                NextRunAtUtc: null,
                CreatedAtUtc: DateTime.UtcNow,
                FailureCount: 0
            ),
            jobName: "step-host",
            namespaceName: "test",
            namespaceId: 1,
            leaseTtlSeconds: 180,
            jobOperations: null!,
            signals: null!,
            alerts: null!,
            executionStore: db.Services().GetRequiredService<ExecutionOperations>(),
            new ThrowingSerializerRegistry(),
            ScriptedSession.Unreachable.GetRequiredService<LocksOperations>(),
            cancellationToken: attempt,
            firing: null,
            deadlineAtUtc: null
        );

    // StartJobStep yields an Invoke decision so the body runs; CompleteJobStep records what the body ended in.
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
                "CompleteJobStep" => new CompleteJobStepResponse(CompleteJobStepOutcomeCode.Failed),
                _ => throw new NotSupportedException(call.Stem),
            }
        );

    private sealed class ThrowingSerializerRegistry : IJobPayloadSerializerRegistry
    {
        public IJobPayloadSerializer Resolve(byte formatId) => throw new NotSupportedException();

        public bool IsRegistered(byte formatId) => false;
    }
}

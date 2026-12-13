using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// A job whose definition is retired never runs again: a claim of it lands Cancelled unrun, and an attempt in flight
/// when the worker learns of the retire finishes but lands Cancelled where it would otherwise re-arm. An attempt that
/// ends the job itself lands as it ended it.
/// </summary>
public sealed class WorkerExecutorRetiredDefinitionTests
{
    [Fact]
    public async Task A_claim_of_a_retired_definition_lands_cancelled_without_running()
    {
        var harness = new WorkerExecutorHarness();
        harness.RetireDefinition();

        Assert.Equal(RunOnceStatus.Completed, await harness.RunAsync());

        Assert.False(harness.HandlerRan);
        AssertCancelledByRetirement(harness.Completion);
    }

    [Fact]
    public async Task A_claim_of_a_retired_definition_with_no_handler_here_lands_cancelled_instead_of_bouncing()
    {
        var harness = new WorkerExecutorHarness();
        harness.RetireDefinition();

        Assert.Equal(RunOnceStatus.Completed, await harness.RunWithNoDescriptorAsync());

        AssertCancelledByRetirement(harness.Completion);
        Assert.DoesNotContain(harness.Log, entry => entry.Message.Contains("no handler in this deployment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_attempt_failing_inside_its_budget_after_the_retire_lands_cancelled_instead_of_retrying()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 3);

        var outcome = await harness.RunAsync(
            (_, _) =>
            {
                harness.RetireDefinition();
                throw new InvalidOperationException("fails after the retire");
            }
        );

        Assert.Equal(RunOnceStatus.Completed, outcome);
        AssertCancelledByRetirement(harness.Completion);
    }

    [Fact]
    public async Task An_attempt_failing_after_the_retire_logs_that_the_job_is_cancelled_not_that_it_retries()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 3);
        var thrown = new InvalidOperationException("fails after the retire");

        await harness.RunAsync(
            (_, _) =>
            {
                harness.RetireDefinition();
                throw thrown;
            }
        );

        var line = Assert.Single(harness.Log, entry => entry.Message.StartsWith("Handler for job", StringComparison.Ordinal));
        Assert.Equal(
            $"Handler for job (harness-job) ({harness.JobRef}) threw, and the job does not retry (the job's definition is retired, so the job is cancelled).",
            line.Message
        );
        Assert.Same(thrown, line.Exception);
    }

    [Theory]
    [InlineData(JobKindCode.Ordinary)]
    [InlineData(JobKindCode.Permanent)]
    public async Task A_job_its_handler_fails_after_the_retire_lands_failed_with_the_handlers_reason(JobKindCode kind)
    {
        var harness = new WorkerExecutorHarness(jobKind: kind);

        var outcome = await harness.RunAsync(
            async (ctx, _) =>
            {
                harness.RetireDefinition();
                await ctx.FailAsync("corrupt payload");
            }
        );

        // Failed is where the job stops whatever becomes of its definition, and the reason is the one an operator needs.
        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventCode.JobFailed, harness.Completion.EventCode);
        Assert.Equal(
            JobStatusCode.Failed,
            kind == JobKindCode.Permanent ? harness.Completion.FinalStatus : (JobStatusCode?)harness.Completion.HandlerStatusCode
        );
        Assert.Equal("corrupt payload", harness.Completion.EventMessage);
    }

    private static void AssertCancelledByRetirement(BoundCompletion completion)
    {
        Assert.Equal((byte)JobStatusCode.Cancelled, completion.HandlerStatusCode);
        Assert.Equal(EventReason.DefinitionRetired, completion.Reason);
        Assert.Equal("The job's definition is retired, so the job does not run again.", completion.EventMessage);
        Assert.Null(completion.RescheduleEventCode);
        Assert.Null(completion.FailureCount);
    }
}

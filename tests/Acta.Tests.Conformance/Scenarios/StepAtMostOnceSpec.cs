using System.Collections.Concurrent;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Handlers for the at-most-once step probes. The body records its invocation per job id so a spec can
/// assert it was never run on the interrupted replay. One handler lets
/// <see cref="StepInterruptedException"/> propagate (uncaught -> parent Failed); the other catches it and
/// continues (caught -> parent proceeds), modelling handler-owned reconciliation policy.
/// </summary>
internal static class AtMostOnceStepHandler
{
    public const string StepName = "charge";

    public static readonly ConcurrentDictionary<long, int> BodyInvocations = new();

    private static Task ChargeAsync(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            StepName,
            step =>
            {
                BodyInvocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
                return Task.CompletedTask;
            },
            atMostOnce: true
        );

    /// <summary>What the wait inside an at-most-once body threw at the call, per job id.</summary>
    public static readonly ConcurrentDictionary<long, Exception> RefusedWaits = new();

    public static Task RunUncaughtAsync(JobContext ctx, CancellationToken ct) => ChargeAsync(ctx, ct);

    /// <summary>How often the checkout step around the unknown charge ran its body, per job id.</summary>
    public static readonly ConcurrentDictionary<long, int> CheckoutInvocations = new();

    /// <summary>
    /// An at-most-once checkout whose body runs the charge whose outcome is unknown, and lets out what the charge threw or,
    /// when it <paramref name="wraps"/>, an error of its own around it.
    /// </summary>
    public static Task RunNestedOutcomeUnknownAsync(JobContext ctx, bool wraps) =>
        ctx.RunStepAsync(
            "checkout",
            async step =>
            {
                CheckoutInvocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
                try
                {
                    await RunOutcomeUnknownAsync(ctx, CaptureTimedOut());
                }
                catch (StepInterruptedException ex) when (wraps)
                {
                    throw new InvalidOperationException("The checkout failed.", ex);
                }
            },
            atMostOnce: true
        );

    /// <summary>A capture that timed out after the request left, so its caller cannot tell whether it went through.</summary>
    public static OutcomeUnknownException CaptureTimedOut() => new("The capture timed out after the request left.", new TimeoutException());

    /// <summary>What an unknown charge's body threw, and the inner exception of what its step's call threw, per job id.</summary>
    public static readonly ConcurrentDictionary<long, (Exception Thrown, Exception? Kept)> UnknownCharges = new();

    /// <summary>A charge whose body throws <paramref name="thrown"/>, which is or carries an unknown outcome.</summary>
    public static async Task RunOutcomeUnknownAsync(JobContext ctx, Exception thrown)
    {
        try
        {
            await ctx.RunStepAsync(
                StepName,
                step =>
                {
                    BodyInvocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
                    throw thrown;
                },
                atMostOnce: true
            );
        }
        catch (StepInterruptedException ex)
        {
            UnknownCharges[ctx.JobId] = (thrown, ex.InnerException);
            throw;
        }
    }

    /// <summary>A charge whose first run ends the job with <paramref name="end"/>, and whose next one goes through.</summary>
    public static Task RunEndedAsync(JobContext ctx, Func<Task> end) =>
        ctx.RunStepAsync(
            StepName,
            step => BodyInvocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1) == 1 ? end() : Task.CompletedTask,
            atMostOnce: true
        );

    public static Task RunWaitInsideAsync(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            StepName,
            async step =>
            {
                try
                {
                    await ctx.WaitSignalAsync("approval");
                }
                catch (Exception ex)
                {
                    RefusedWaits[ctx.JobId] = ex;
                    throw;
                }
            },
            atMostOnce: true
        );

    // A wait begun outside the body whose control flow the body ends with, as a wait started before the step and awaited
    // inside it does.
    public static async Task RunCarriedWaitAsync(JobContext ctx, CancellationToken ct)
    {
        JobControlException? carried = null;
        try
        {
            await ctx.WaitSignalAsync("approval");
        }
        catch (JobControlException ex)
        {
            carried = ex;
        }

        await ctx.RunStepAsync(StepName, step => Task.FromException(carried!), atMostOnce: true);
    }

    /// <summary>The charge, then an ordinary step of its name in the same execution, which reads the charge's record.</summary>
    public static async Task RunThenOrdinaryAsync(JobContext ctx, CancellationToken ct)
    {
        await ChargeAsync(ctx, ct);
        await ctx.RunStepAsync(StepName, step =>
        {
            BodyInvocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
            return Task.CompletedTask;
        });
    }

    public static async Task RunCaughtAsync(JobContext ctx, CancellationToken ct)
    {
        try
        {
            await ChargeAsync(ctx, ct);
        }
        catch (StepInterruptedException)
        {
            // Handler-owned policy: reconcile externally (elided) and continue. The job still completes.
        }
    }
}

/// <summary>Spec-local manifest with the at-most-once probes, isolated from TestJobsManifest.</summary>
public sealed class AtMostOnceStepManifest : IJobManifest
{
    public const string UncaughtProbe = "at-most-once-uncaught";
    public const string CaughtProbe = "at-most-once-caught";
    public const string WaitInsideProbe = "at-most-once-wait-inside";
    public const string CarriedWaitProbe = "at-most-once-carried-wait";
    public const string OutcomeUnknownProbe = "at-most-once-outcome-unknown";
    public const string WrappedUnknownProbe = "at-most-once-wrapped-unknown";
    public const string UnknownBesideFailureProbe = "at-most-once-unknown-beside-failure";
    public const string NestedOutcomeUnknownProbe = "at-most-once-nested-outcome-unknown";
    public const string NestedWrappedUnknownProbe = "at-most-once-nested-wrapped-unknown";
    public const string ThenOrdinaryProbe = "at-most-once-then-ordinary";
    public const string FailInsideProbe = "at-most-once-fail-inside";
    public const string CancelInsideProbe = "at-most-once-cancel-inside";
    public const string ResetThenFailProbe = "at-most-once-reset-then-fail";

    public static JobDescriptorManifest Descriptors { get; } =
        new(
            "default",
            [
                Probe(UncaughtProbe, AtMostOnceStepHandler.RunUncaughtAsync),
                UnknownProbe(OutcomeUnknownProbe, AtMostOnceStepHandler.CaptureTimedOut),
                // An exception of Acta's own on the way in hides nothing.
                UnknownProbe(WrappedUnknownProbe, () =>
                    new InvalidOperationException(
                        "The payment client failed.",
                        new StepFailedException("capture", "the call failed", AtMostOnceStepHandler.CaptureTimedOut())
                    )
                ),
                // The unknown is not the aggregate's first exception, the one its InnerException answers.
                UnknownProbe(UnknownBesideFailureProbe, () =>
                    new AggregateException(
                        new InvalidOperationException("The receipt was refused."),
                        AtMostOnceStepHandler.CaptureTimedOut()
                    )
                ),
                Probe(NestedOutcomeUnknownProbe, (ctx, _) => AtMostOnceStepHandler.RunNestedOutcomeUnknownAsync(ctx, wraps: false)),
                Probe(NestedWrappedUnknownProbe, (ctx, _) => AtMostOnceStepHandler.RunNestedOutcomeUnknownAsync(ctx, wraps: true)),
                Probe(CaughtProbe, AtMostOnceStepHandler.RunCaughtAsync),
                Probe(WaitInsideProbe, AtMostOnceStepHandler.RunWaitInsideAsync),
                Probe(CarriedWaitProbe, AtMostOnceStepHandler.RunCarriedWaitAsync),
                Probe(ThenOrdinaryProbe, AtMostOnceStepHandler.RunThenOrdinaryAsync),
                Probe(FailInsideProbe, (ctx, _) => AtMostOnceStepHandler.RunEndedAsync(ctx, () => ctx.FailAsync("card declined"))),
                Probe(CancelInsideProbe, (ctx, _) => AtMostOnceStepHandler.RunEndedAsync(ctx, () => ctx.CancelAsync("card declined"))),
                Probe(ResetThenFailProbe, (ctx, _) => AtMostOnceStepHandler.RunEndedAsync(ctx, async () =>
                    {
                        await ctx.ResetStateAsync();
                        await ctx.FailAsync("card declined");
                    })),
            ]
        );

    private static JobDescriptor UnknownProbe(string name, Func<Exception> thrown) =>
        Probe(name, (ctx, _) => AtMostOnceStepHandler.RunOutcomeUnknownAsync(ctx, thrown()));

    private static JobDescriptor Probe(string name, Func<JobContext, CancellationToken, Task> run) =>
        new(
            JobName: name,
            HandlerType: typeof(AtMostOnceStepHandler),
            MethodName: name,
            InputType: typeof(NoInput),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriority.Normal,
            MaxAttempts: 5,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.OnFailure,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Invoker: async (_, _, ctx, ct) =>
            {
                await run(ctx, ct);
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: static (_, _) => new NoInput(),
            SerializeResult: null
        );
}

/// <summary>
/// Conformance for at-most-once steps (<c>ctx.RunStepAsync(..., atMostOnce: true)</c>). The body
/// runs zero or one times, never twice: a first invocation still runs, but a step re-entered on replay
/// while still pending (a worker died after <c>start_job_step</c> recorded the pending row and before
/// <c>record_job_step</c>) is not re-invoked. Instead the step terminalizes <c>Interrupted</c> and
/// <c>RunStepAsync</c> throws <see cref="StepInterruptedException"/>, which is handler-owned policy:
/// uncaught it fails the parent terminally (no retry burn), caught it lets the parent proceed. A wait
/// inside the body is refused at the call, since its resume would replay the body.
/// </summary>
[ConformanceSpec(
    "step.at-most-once",
    "At-most-once step re-entered before completion is interrupted",
    Area = "Steps",
    Contract = "AtMostOnce runs the body 0 or 1 times: a re-entered pending step terminalizes Interrupted, and a wait inside the body is refused before it arms anything."
)]
public sealed class StepAtMostOnceSpec : ActaRuntimeTestBase<ConformanceFixture, AtMostOnceStepManifest>
{
    private const string StepName = AtMostOnceStepHandler.StepName;

    [Fact(DisplayName = "A first invocation of an at-most-once step still runs the body (Invoke)")]
    public async Task First_invocation_still_invokes()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.UncaughtProbe, JobPayload.None),
            ct
        );

        // No prior row: start_job_step inserts pending and returns Invoke even under at-most-once. The flag
        // only governs re-entry of an already-started step, never the first legitimate run.
        var start = await Services
            .GetRequiredService<ExecutionOperations>()
            .StartJobStepAsync(await ExecutingAsync(enqueued, ct), StepName, atMostOnce: true, ct);
        Assert.Equal(StartJobStepOutcomeCode.Invoke, start.Outcome);
    }

    [Fact(DisplayName = "An ordinary step named as an at-most-once step this execution finished reads its record")]
    public async Task An_ordinary_step_after_an_at_most_once_step_of_its_name_reads_the_record()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.ThenOrdinaryProbe, JobPayload.None),
            ct
        );

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, AtMostOnceStepHandler.BodyInvocations[enqueued.JobId]);
    }

    [Fact(DisplayName = "A pending step re-entered under at-most-once terminalizes Interrupted, version-idempotent")]
    public async Task Re_entry_terminalizes_interrupted_without_a_second_version_bump()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.UncaughtProbe, JobPayload.None),
            ct
        );

        // Durably start the step (pending) without completing it: models an attempt that recorded the
        // step start and then crashed.
        var job = await ExecutingAsync(enqueued, ct);
        var staged = await Services.GetRequiredService<ExecutionOperations>().StartJobStepAsync(job, StepName, atMostOnce: false, ct);
        Assert.Equal(StartJobStepOutcomeCode.Invoke, staged.Outcome);

        // First re-entry under at-most-once poisons the step to Interrupted (one transition, one bump).
        var first = await Services.GetRequiredService<ExecutionOperations>().StartJobStepAsync(job, StepName, atMostOnce: true, ct);
        Assert.Equal(StartJobStepOutcomeCode.Interrupted, first.Outcome);

        var row1 = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Interrupted, row1.Status);
        var versionAfterInterrupt = row1.Version;

        // A later replay of an already-Interrupted step returns Interrupted again with NO further mutation.
        var second = await Services.GetRequiredService<ExecutionOperations>().StartJobStepAsync(job, StepName, atMostOnce: true, ct);
        Assert.Equal(StartJobStepOutcomeCode.Interrupted, second.Outcome);

        var row2 = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Interrupted, row2.Status);
        Assert.Equal(versionAfterInterrupt, row2.Version);
    }

    [Fact(DisplayName = "Uncaught StepInterruptedException fails the parent terminally without re-invoking the body")]
    public async Task Uncaught_interruption_fails_the_parent_and_explain_reports_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.UncaughtProbe, JobPayload.None),
            ct
        );

        // Stage a pending, never-completed step, then replay through the real runtime.
        await StartedThenLostAsync(enqueued, ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        // The body was never invoked on the replay.
        Assert.False(AtMostOnceStepHandler.BodyInvocations.ContainsKey(enqueued.JobId));

        // start_job_step stamped the step terminal Interrupted.
        var row = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Interrupted, row.Status);

        // Explain surfaces the interruption at both job and step level.
        var x = await Jobs.ExplainAsync(JobLookup.ById(enqueued.JobId), ct);
        Assert.NotNull(x);
        Assert.Equal(JobStatus.Failed, x!.Status);
        var step = Assert.Single(x.Steps);
        Assert.Equal(StepStatus.Interrupted, step.Status);
        Assert.Contains("reconcile", step.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Theory(
        DisplayName = "A body that throws OutcomeUnknownException, bare, wrapped or in an aggregate, ends the step as a crash does, and a restart does not run it again"
    )]
    [InlineData(AtMostOnceStepManifest.OutcomeUnknownProbe)]
    [InlineData(AtMostOnceStepManifest.WrappedUnknownProbe)]
    [InlineData(AtMostOnceStepManifest.UnknownBesideFailureProbe)]
    public async Task Outcome_unknown_ends_the_step_as_a_crash_does(string probe)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);

        // The failure names the unknown outcome, not what carried it, and fails the job at once, with no retry.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var x = await Jobs.ExplainAsync(JobLookup.ById(enqueued.JobId), ct);
        Assert.Equal(JobStatus.Failed, x!.Status);
        Assert.StartsWith(
            $"Step '{StepName}' could not tell whether its effect happened: The capture timed out after the request left. ",
            x.Reason,
            StringComparison.Ordinal
        );

        // What the body threw is kept whole.
        var (thrown, kept) = AtMostOnceStepHandler.UnknownCharges[enqueued.JobId];
        Assert.Same(thrown, kept);

        // A restart re-enters the step, which interrupts it, and the body stays at its one run.
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "provider answered", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, AtMostOnceStepHandler.BodyInvocations[enqueued.JobId]);
        Assert.Equal(StepStatus.Interrupted, (await ReadStepAsync(enqueued.JobId, ct)).Status);
    }

    [Theory(DisplayName = "A body that fails or cancels its job ends the step Failed with its reason, and a restart runs it again")]
    [InlineData(AtMostOnceStepManifest.FailInsideProbe, JobStatus.Failed)]
    [InlineData(AtMostOnceStepManifest.CancelInsideProbe, JobStatus.Cancelled)]
    public async Task A_body_that_ends_the_job_ends_its_step_failed(string probe, JobStatus landed)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);

        _ = await Runtime.RunOnceAsync(enqueued, ct);
        var row = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal((StepStatus.Failed, "card declined"), (row.Status, row.FailureMessage));
        var ended = await Jobs.ExplainAsync(enqueued, ct);
        Assert.Equal((landed, "card declined"), (ended!.Status, ended.Reason));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "new card", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(2, AtMostOnceStepHandler.BodyInvocations[enqueued.JobId]);
        Assert.Equal(StepStatus.Succeeded, (await ReadStepAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A body that resets the job's state and then fails the job ends it at once, with no retry")]
    public async Task A_body_that_resets_the_job_and_fails_it_is_not_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.ResetThenFailProbe, JobPayload.None),
            ct
        );

        _ = await Runtime.RunOnceAsync(enqueued, ct);
        var ended = await Jobs.ExplainAsync(enqueued, ct);
        Assert.Equal((JobStatus.Failed, "card declined"), (ended!.Status, ended.Reason));
        Assert.Equal(1, AtMostOnceStepHandler.BodyInvocations[enqueued.JobId]);
    }

    [Theory(
        DisplayName = "An at-most-once step around one whose outcome is unknown stays started too, wrapped or not, and a restart runs neither body"
    )]
    [InlineData(AtMostOnceStepManifest.NestedOutcomeUnknownProbe)]
    [InlineData(AtMostOnceStepManifest.NestedWrappedUnknownProbe)]
    public async Task Outcome_unknown_inside_an_at_most_once_step_leaves_both_started(string probe)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var x = await Jobs.ExplainAsync(enqueued, ct);
        Assert.StartsWith(
            $"Step 'checkout' could not tell whether its effect happened: step '{StepName}' inside it could not either. ",
            x!.Reason,
            StringComparison.Ordinal
        );
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "provider answered", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, AtMostOnceStepHandler.CheckoutInvocations[enqueued.JobId]);
        Assert.Equal(1, AtMostOnceStepHandler.BodyInvocations[enqueued.JobId]);
    }

    [Fact(DisplayName = "Caught StepInterruptedException lets the parent proceed to Succeeded")]
    public async Task Caught_interruption_lets_the_parent_complete()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.CaughtProbe, JobPayload.None),
            ct
        );

        await StartedThenLostAsync(enqueued, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        // Body still never ran, but the handler reconciled and the job completed.
        Assert.False(AtMostOnceStepHandler.BodyInvocations.ContainsKey(enqueued.JobId));

        var row = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Interrupted, row.Status);

        var status = (await Jobs.GetStatusAsync(JobLookup.ById(enqueued.JobId), ct))?.Status;
        Assert.Equal(JobStatus.Succeeded, status);
    }

    [Fact(DisplayName = "A wait inside an at-most-once body is refused at the call and arms nothing")]
    public async Task Wait_inside_an_at_most_once_body_is_refused_at_the_call()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.WaitInsideProbe, JobPayload.None),
            ct
        );

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var refused = Assert.IsType<InvalidOperationException>(AtMostOnceStepHandler.RefusedWaits[enqueued.JobId]);
        Assert.Contains("AtMostOnce", refused.Message, StringComparison.Ordinal);
        Assert.Contains("out of the step", refused.Message, StringComparison.Ordinal);

        // The wait armed no checkpoint, and the body's failure is the step's terminal one, so it never runs again.
        Assert.Empty(await ReadSignalsAsync(enqueued.JobId, ct));
        var row = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Failed, row.Status);
        Assert.Equal(refused.Message, row.FailureMessage);
        Assert.Equal(JobStatus.Failed, (await ReadJobAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A wait begun outside an at-most-once body and ended in it is refused and fails the step")]
    public async Task A_wait_carried_into_an_at_most_once_body_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, AtMostOnceStepManifest.CarriedWaitProbe, JobPayload.None),
            ct
        );

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var row = await ReadStepAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Failed, row.Status);
        Assert.Contains($"inside the AtMostOnce step '{StepName}' is refused", row.FailureMessage, StringComparison.Ordinal);
        Assert.Equal(JobStatus.Failed, (await ReadJobAsync(enqueued.JobId, ct)).Status);
    }

    // The job staged Executing, as a claim leaves it, so the step writes pass the execution fence.
    private Task<ExecutionFence> ExecutingAsync(EnqueueJobResponse enqueued, CancellationToken ct) =>
        ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct);

    // An attempt that started the step and was lost before completing it, leaving the job Ready for the replay.
    private async Task StartedThenLostAsync(EnqueueJobResponse enqueued, CancellationToken ct)
    {
        var lost = await ExecutingAsync(enqueued, ct);
        await Services.GetRequiredService<ExecutionOperations>().StartJobStepAsync(lost, StepName, atMostOnce: false, ct);
        await ChaosSpecHelpers.SetReadyAsync(Db, enqueued.JobId, ct);
    }

    private async Task<StepEntity> ReadStepAsync(long jobId, CancellationToken ct)
    {
        var steps = await Db.From<StepEntity>().Where(s => s.JobId == jobId && s.StepName == StepName).ToListAsync(ct);
        return Assert.Single(steps);
    }
}

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// Pins which outcome an attempt lands when something other than the handler's return decides it: a control verb
/// called inside a step body, a step failed before this attempt, and a service that throws while the attempt's
/// scope is disposed after the outcome is decided; and that the handler's failure line says what lands, or that recovery
/// reclaims the job when the worker stops before the write; and that the write carries the alert profile the worker
/// holds as it lands.
/// </summary>
public sealed class WorkerExecutorOutcomeTests
{
    [Fact]
    public async Task A_fail_inside_a_step_body_fails_the_job_not_the_step()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static (ctx, ct) => ctx.RunStepAsync(WorkerExecutorHarness.StepName, async step => await ctx.FailAsync("bad input"))
        );

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal((byte)JobStatus.Failed, harness.Completion.HandlerStatusCode);
        Assert.Equal(EventReason.HandlerFailed, harness.Completion.Reason);
        Assert.Equal(EventCode.JobFailed, harness.Completion.EventCode);
    }

    [Fact]
    public async Task A_handler_that_returns_after_swallowing_its_reschedule_fails_without_a_retry()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static async (ctx, ct) =>
            {
                try
                {
                    await ctx.RescheduleAsync(TimeSpan.FromMinutes(1));
                }
                catch (JobControlException)
                {
                    // Swallowed: the handler goes on as if the reschedule had returned.
                }
            }
        );

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal((byte)JobStatus.Failed, harness.Completion.HandlerStatusCode);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Contains("went on after RescheduleAsync", harness.Completion.EventMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("echo", "the wait for child 'echo'")]
    [InlineData(null, "the wait for child job_019826f0000070008000000000000005")]
    public void A_swallowed_child_wait_names_the_child_as_its_parent_named_it(string? childName, string described)
    {
        // A child the attempt did not enqueue has no name here, so it is named by its ref.
        var swallowed = new SwallowedControlException(
            new SignalSuspendSignal(RaiseChildLatch.Name(new Guid("019826f0-0000-7000-8000-000000000005")), childName: childName)
        );

        Assert.Contains($"went on after {described} ended the attempt", swallowed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_swallowed_call_is_named_as_the_handler_made_it_with_the_catch_that_lets_it_through()
    {
        (JobControlException Control, string Described)[] calls =
        [
            (new SuspendSignal("nap", DateTime.UnixEpoch, null), "a sleep"),
            (new SignalSuspendSignal("approved"), "the wait for signal 'approved'"),
            (new HandlerFailException("gave up"), "FailAsync"),
            (new HandlerCancelException("gave up"), "CancelAsync"),
            (new HandlerPauseException("gave up"), "PauseAsync"),
        ];

        foreach (var (control, described) in calls)
        {
            Assert.Equal(
                $"The handler went on after {described} ended the attempt by throwing a JobControlException. "
                    + "Either a catch swallowed it, so let it through: catch (Exception ex) when (ex is not JobControlException). "
                    + "Or the call's task was not awaited, as in a Task.WhenAny race, so await the call itself.",
                new SwallowedControlException(control).Message
            );
        }
    }

    [Fact]
    public async Task A_wrapped_reschedule_to_an_instant_is_named_by_its_own_call()
    {
        var harness = new WorkerExecutorHarness();

        await harness.RunAsync(static (ctx, ct) => Wrapped(() => ctx.RescheduleUntilAsync(DateTimeOffset.UtcNow.AddMinutes(1))));

        Assert.StartsWith(
            "InvalidOperationException wrapped the JobControlException that RescheduleUntilAsync threw",
            harness.Completion.EventMessage,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task A_handler_that_lets_its_reschedule_out_wrapped_fails_without_a_retry_naming_the_wrapper_and_the_call()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(static (ctx, ct) => Wrapped(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1))));

        // Every attempt would wrap the reschedule again, so no retry can help.
        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal((byte)JobStatus.Failed, harness.Completion.HandlerStatusCode);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Equal(
            "InvalidOperationException wrapped the JobControlException that RescheduleAsync threw to end the attempt. "
                + "Let it through as it is: await the call instead of blocking on it, and filter the catch that wraps it: "
                + "catch (Exception ex) when (ex is not JobControlException).",
            harness.Completion.EventMessage
        );
        // The log keeps the wrapper and its stack under the named failure.
        Assert.Contains(harness.Log, entry => entry.Exception is SwallowedControlException { InnerException: InvalidOperationException });
    }

    [Fact]
    public async Task A_wrapped_fail_ends_the_job_as_a_wrapped_control_not_as_the_handlers_fail()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(static (ctx, ct) => Wrapped(() => ctx.FailAsync("bad input")));

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Contains("wrapped the JobControlException that FailAsync threw", harness.Completion.EventMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_wrapped_control_that_came_out_of_a_step_keeps_the_steps_name_in_its_facts()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        await harness.RunAsync(
            static (ctx, _) => ctx.RunStepAsync("charge", _ => Wrapped(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1))))
        );

        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Equal(",\"step\":\"charge\"", harness.Completion.ReasonFacts);
    }

    private static async Task Wrapped(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("The platform call failed.", ex);
        }
    }

    [Fact]
    public async Task A_real_failure_beside_a_reschedule_in_one_aggregate_is_retried()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static async (ctx, ct) =>
            {
                try
                {
                    await ctx.RescheduleAsync(TimeSpan.FromMinutes(1));
                }
                catch (JobControlException control)
                {
                    throw new AggregateException(control, new TimeoutException("no answer"));
                }
            }
        );

        Assert.Equal(RunOnceStatus.Retrying, outcome);
        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
    }

    [Fact]
    public async Task An_exception_around_a_control_this_attempt_did_not_throw_is_retried()
    {
        var harness = new WorkerExecutorHarness();

        // A shared circuit breaker hands a job the exception another job's attempt opened it with.
        var outcome = await harness.RunAsync(
            static (_, _) =>
                throw new InvalidOperationException("The circuit is open.", new RescheduleJobException(TimeSpan.FromMinutes(1)))
        );

        Assert.Equal(RunOnceStatus.Retrying, outcome);
        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
    }

    [Fact]
    public async Task A_control_another_attempt_threw_fails_this_one_as_an_error_would()
    {
        var harness = new WorkerExecutorHarness();

        // A task that another job's FailAsync ended, kept in a cache, throws that job's control when this one awaits it.
        var outcome = await harness.RunAsync(
            static (ctx, ct) => throw new HandlerFailException("the other job gave up") { Attempt = new object() }
        );

        Assert.Equal(RunOnceStatus.Retrying, outcome);
        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
        Assert.StartsWith(
            "A JobControlException that FailAsync threw for another attempt was thrown in this one.",
            harness.Completion.EventMessage,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_attempts_control_fails_the_step_it_is_thrown_in_as_an_error_would(bool atMostOnce)
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        var outcome = await harness.RunAsync(
            (ctx, _) =>
                ctx.RunStepAsync(
                    "charge",
                    static _ => Task.FromException(new HandlerFailException("the other job gave up") { Attempt = new object() }),
                    atMostOnce: atMostOnce
                )
        );

        // An ordinary step's failure is retried, and an at-most-once step's ends the job at once: neither is obeyed as a fail.
        Assert.Equal(atMostOnce ? RunOnceStatus.Failed : RunOnceStatus.Retrying, outcome);
        Assert.Equal(atMostOnce ? EventReason.NonRetryableException : EventReason.UnhandledException, harness.Completion.Reason);
        Assert.Equal(",\"step\":\"charge\"", harness.Completion.ReasonFacts);
        Assert.Contains("FailAsync threw for another attempt", harness.Completion.EventMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_attempts_control_out_of_a_step_results_serializer_leaves_the_result_unrecorded()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        var outcome = await harness.RunAsync(
            static (ctx, _) => ctx.RunStepAsync("quote", static _ => Task.FromResult(new ResultThatMeetsAKeptControl()))
        );

        // The body has run, so the job fails for good and no retry runs it again.
        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Contains("could not be serialized", harness.Completion.EventMessage, StringComparison.Ordinal);
    }

    /// <summary>A result whose getter blocks on a kept task that a control of another attempt ended.</summary>
    public sealed class ResultThatMeetsAKeptControl
    {
        private readonly Task<string> _kept = Task.FromException<string>(
            new HandlerFailException("the other job gave up") { Attempt = new object() }
        );

        public string Value => _kept.GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_attempts_control_is_not_this_attempts_even_after_it_threw_its_own(bool wrapped)
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            async (ctx, ct) =>
            {
                try
                {
                    await ctx.RescheduleAsync(TimeSpan.FromMinutes(1));
                }
                catch (JobControlException) { }

                // The mark of the attempt that opened the circuit, another job's.
                var foreign = new RescheduleJobException(TimeSpan.FromMinutes(1)) { Attempt = new object() };
                throw wrapped ? new InvalidOperationException("The circuit is open.", foreign) : foreign;
            }
        );

        Assert.Equal(RunOnceStatus.Retrying, outcome);
        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
    }

    [Fact]
    public async Task A_second_control_of_its_own_ends_the_attempt_after_the_first_was_caught()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static async (ctx, ct) =>
            {
                await Assert.ThrowsAsync<RescheduleJobException>(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)));
                await ctx.FailAsync("bad input");
            }
        );

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.HandlerFailed, harness.Completion.Reason);
    }

    [Fact]
    public async Task A_handler_that_blocks_on_a_task_a_control_ended_fails_the_job_at_once()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static (ctx, ct) =>
            {
                Task.Run(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)), ct).Wait(ct);
                return Task.CompletedTask;
            }
        );

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Contains(
            "AggregateException wrapped the JobControlException that RescheduleAsync threw",
            harness.Completion.EventMessage,
            StringComparison.Ordinal
        );
    }

    private static readonly object Attempt = new();

    public static TheoryData<Exception, JobControlException?> Wrappers
    {
        get
        {
            var first = new SignalSuspendSignal("approved") { Attempt = Attempt };
            var second = new SuspendSignal("nap", DateTime.UnixEpoch, null) { Attempt = Attempt };
            var foreign = new SignalSuspendSignal("approved") { Attempt = new object() };
            var unmarked = new SignalSuspendSignal("approved");
            var failure = new TimeoutException("no answer");
            var wrapper = new InvalidOperationException("once", first);
            return new()
            {
                { wrapper, first },
                { new InvalidOperationException("twice", wrapper), first },
                { new AggregateException(first, second), first },
                { new AggregateException(first), first },
                { new InvalidOperationException("around an aggregate", new AggregateException(wrapper, second)), first },
                { new AggregateException(new AggregateException(first), new AggregateException(second)), first },
                { new AggregateException(), null },
                { new AggregateException(first, failure), null },
                { new AggregateException(failure, first), null },
                { new AggregateException(first, failure, second), null },
                { new AggregateException(new AggregateException(first, failure), second), null },
                { new AggregateException(first, new AggregateException()), null },
                { first, null },
                { failure, null },
                // Another attempt's control is none of this one's, alone or beside one that is.
                { new InvalidOperationException("foreign", foreign), null },
                { new InvalidOperationException("unmarked", unmarked), null },
                { new AggregateException(first, foreign), null },
                { new AggregateException(foreign, first), null },
                // What Acta threw is its own verdict, at the top or inside a wrapper.
                { new SwallowedControlException(first), null },
                { new StepFailedException("charge", "declined", wrapper), null },
                { new InvalidOperationException("around a failed step", new StepFailedException("charge", "declined", wrapper)), null },
            };
        }
    }

    [Theory]
    [MemberData(nameof(Wrappers))]
    public void An_exception_wraps_a_control_when_every_path_inside_it_ends_at_one(Exception exception, JobControlException? wrapped) =>
        Assert.Same(wrapped, NonRetryableExceptions.WrappedControl(exception, Attempt));

    [Fact]
    public async Task A_replayed_step_result_its_type_cannot_read_fails_the_job_at_once_naming_the_step()
    {
        var harness = new WorkerExecutorHarness(replayedStepResult: "\"not a number\""u8.ToArray());

        var outcome = await harness.RunAsync(
            static (ctx, ct) => ctx.RunStepAsync(WorkerExecutorHarness.StepName, static step => Task.FromResult(42))
        );

        // Every attempt would read the same stored bytes, so no retry can help.
        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Contains(
            $"Step '{WorkerExecutorHarness.StepName}' recorded a result that cannot be read as 'System.Int32'",
            harness.Completion.EventMessage,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public async Task A_reschedule_without_a_reason_records_none()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(static (ctx, ct) => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)));

        Assert.Equal(RunOnceStatus.Rescheduled, outcome);
        Assert.Equal(EventReason.HandlerRescheduled, harness.Completion.Reason);
        Assert.Null(harness.Completion.EventMessage);
    }

    [Fact]
    public async Task A_handler_that_rethrows_its_control_flow_keeps_its_outcome()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            static async (ctx, ct) =>
            {
                try
                {
                    await ctx.RescheduleAsync(TimeSpan.FromMinutes(1));
                }
                catch (JobControlException)
                {
                    throw;
                }
            }
        );

        Assert.Equal(RunOnceStatus.Rescheduled, outcome);
        Assert.Equal(EventReason.HandlerRescheduled, harness.Completion.Reason);
    }

    [Fact]
    public async Task An_uncaught_failed_step_fails_the_job_at_once_instead_of_retrying_it()
    {
        // Every retry would replay the failed step and throw again, so the budget is not spent on it.
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        var outcome = await harness.RunAsync(static (_, _) => throw new StepFailedException(WorkerExecutorHarness.StepName, "declined"));

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Null(harness.Completion.RescheduleEventCode);
    }

    [Fact]
    public async Task A_failure_that_came_out_of_a_step_names_the_innermost_step_in_its_facts()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        await harness.RunAsync(
            static (ctx, _) =>
                ctx.RunStepAsync("outer", _ =>
                    ctx.RunStepAsync("inner", static _ => Task.FromException(new InvalidOperationException("declined")))
                )
        );

        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
        Assert.Equal(",\"step\":\"inner\"", harness.Completion.ReasonFacts);
    }

    [Fact]
    public async Task A_failure_after_a_caught_step_failure_names_no_step()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        await harness.RunAsync(
            static async (ctx, _) =>
            {
                try
                {
                    await ctx.RunStepAsync("caught", static _ => Task.FromException(new InvalidOperationException("declined")));
                }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException("the handler's own");
                }
            }
        );

        Assert.Equal(EventReason.UnhandledException, harness.Completion.Reason);
        Assert.Null(harness.Completion.ReasonFacts);
    }

    [Theory]
    [InlineData("go", ",\"signal\":\"go\"")]
    [InlineData("no \"name\"", null)]
    public async Task A_thrown_signal_timeout_names_its_signal_when_it_is_a_stored_name(string signalName, string? facts)
    {
        var harness = new WorkerExecutorHarness();

        await harness.RunAsync((_, _) => throw new SignalWaitTimeoutException(signalName));

        Assert.Equal(EventReason.WaitTimedOut, harness.Completion.Reason);
        Assert.Equal(facts, harness.Completion.ReasonFacts);
    }

    // ThrowIfFailed, ThrowIfAnyFailed and ValueOrThrow on a waited job: a retry reads the same latch, or the same expired
    // wait, and throws again.
    public static TheoryData<Exception> WaitedJobFailures =>
        [
            new JobFailedException(7, JobRef.New(), JobStatus.Failed),
            new ChildGroupException([]),
            new JobWaitTimeoutException(7, JobRef.New()),
            new JobResultMissingException(7, JobRef.New()),
            new SignalValueMissingException("approval"),
        ];

    [Theory]
    [MemberData(nameof(WaitedJobFailures))]
    public async Task A_waited_job_failure_rethrown_fails_the_job_at_once(Exception thrown)
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);

        var outcome = await harness.RunAsync((_, _) => throw thrown);

        Assert.Equal(RunOnceStatus.Failed, outcome);
        Assert.Equal(EventReason.NonRetryableException, harness.Completion.Reason);
        Assert.Null(harness.Completion.RescheduleEventCode);
    }

    // Every retry would build the handler from the same registrations, while the handler's own
    // InvalidOperationException, its base type, still retries.
    [Theory]
    [InlineData(true, EventReason.NonRetryableException)]
    [InlineData(false, EventReason.UnhandledException)]
    public async Task A_handler_DI_cannot_build_fails_the_job_at_once(bool activation, string reason)
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 10);
        var missing = new InvalidOperationException("Unable to resolve service for type 'Clock' while attempting to activate 'Biller'.");
        Exception thrown = activation ? new HandlerActivationException(typeof(WorkerExecutorOutcomeTests), missing) : missing;

        var outcome = await harness.RunAsync((_, _) => throw thrown);

        Assert.Equal(activation ? RunOnceStatus.Failed : RunOnceStatus.Retrying, outcome);
        Assert.Equal(reason, harness.Completion.Reason);
        Assert.Equal(thrown.Message, harness.Completion.EventMessage);
    }

    [Fact]
    public async Task A_handler_that_throws_with_budget_left_logs_its_ref_attempt_and_retry()
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 3, failureCount: 1);
        var thrown = new InvalidOperationException("503 from the carrier");

        var outcome = await harness.RunAsync((_, _) => throw thrown);

        Assert.Equal(RunOnceStatus.Retrying, outcome);
        var warning = Assert.Single(harness.Log, entry =>
            entry.Level == LogLevel.Warning && entry.Message.StartsWith("Handler for job", StringComparison.Ordinal)
        );
        Assert.Matches(
            $@"^Handler for job \(harness-job\) \({harness.JobRef}\) threw on attempt \(2 of 3, InvalidOperationException: 503 from the carrier\); the job retries in {harness.Completion.RescheduleDelaySeconds * 1000}ms\.$",
            warning.Message
        );
        Assert.Null(warning.Exception);

        // The stack goes to Debug, so an outage downstream warns one short line per attempt.
        var stack = Assert.Single(harness.Log, entry => entry.Level == LogLevel.Debug);
        Assert.Equal($"Handler for job (harness-job) ({harness.JobRef}) threw on attempt (2 of 3), which the job retries.", stack.Message);
        Assert.Same(thrown, stack.Exception);
    }

    // A cancel ends the job while its attempt runs, and the handler then throws with budget left. A row that matches
    // no more and executes or has succeeded is the job's next attempt, which is the retry itself: this attempt's
    // write landed and lost its answer.
    [Theory]
    [InlineData(JobStatus.Cancelled, true)]
    [InlineData(JobStatus.Executing, false)]
    [InlineData(JobStatus.Succeeded, false)]
    public async Task A_retry_announced_for_a_job_cancelled_meanwhile_is_taken_back(JobStatus rowStatus, bool takenBack)
    {
        var harness = new WorkerExecutorHarness(
            maxAttempts: 3,
            failureCount: 1,
            completionAction: CompleteExecutionsAction.AlreadyTerminal,
            unmatchedRowStatus: rowStatus
        );

        await harness.RunAsync(static (_, _) => throw new InvalidOperationException("503 from the carrier"));

        Assert.Contains(harness.Log, entry => entry.Message.Contains("the job retries in", StringComparison.Ordinal));
        var line = $"Job (harness-job) ({harness.JobRef}) was cancelled, so its failed attempt leads to no retry.";
        Assert.Equal(takenBack, harness.Log.Any(entry => entry.Message == line));
    }

    [Theory]
    [InlineData(2, "attempt 3 of 3 spent the budget, so the job failed for good")]
    [InlineData(0, "NotImplementedException is never retried, so the job failed for good")]
    public async Task A_handler_that_throws_for_the_last_time_logs_that_the_job_does_not_retry(int failureCount, string why)
    {
        var harness = new WorkerExecutorHarness(maxAttempts: 3, failureCount: failureCount);
        Exception thrown = failureCount == 0 ? new NotImplementedException() : new InvalidOperationException();

        var outcome = await harness.RunAsync((_, _) => throw thrown);

        Assert.Equal(RunOnceStatus.Failed, outcome);
        var line = Assert.Single(harness.Log, entry => entry.Message.StartsWith("Handler for job", StringComparison.Ordinal));
        Assert.Equal($"Handler for job (harness-job) ({harness.JobRef}) threw, and the job does not retry ({why}).", line.Message);
        Assert.Same(thrown, line.Exception);
    }

    [Fact]
    public async Task A_handler_whose_retry_passes_the_deadline_by_its_completion_logs_that_the_job_is_cancelled()
    {
        // The handler throws with its one-second retry still inside the Strict deadline, and the attempt's services take
        // long enough to dispose that, by the time the completion is planned, the retry would land past it. A start-up
        // slow enough to pass the deadline cancels the job at admission, which leaves nothing to judge, so the trial
        // runs again.
        var trials = Stopwatch.StartNew();
        var thrown = new InvalidOperationException("503 from the carrier");
        var handlerRan = false;
        WorkerExecutorHarness harness;
        RunOnceStatus outcome;
        do
        {
            Assert.True(trials.Elapsed < TimeSpan.FromSeconds(60), "no trial ran its handler before its deadline passed.");
            harness = new WorkerExecutorHarness(
                deadlineAtUtc: DateTime.UtcNow.AddMilliseconds(1200),
                scopeDisposalTime: TimeSpan.FromMilliseconds(300),
                backoff: "1s"
            );
            outcome = await harness.RunAsync(
                (_, _) =>
                {
                    handlerRan = true;
                    throw thrown;
                }
            );
        } while (!handlerRan);

        Assert.Equal(RunOnceStatus.Cancelled, outcome);
        Assert.Equal(EventReason.DeadlineExceeded, harness.Completion.Reason);
        Assert.Equal("Next retry would exceed the job deadline.", harness.Completion.EventMessage);
        var line = Assert.Single(harness.Log, entry => entry.Message.StartsWith("Handler for job", StringComparison.Ordinal));
        Assert.Equal(
            $"Handler for job (harness-job) ({harness.JobRef}) threw, and the job does not retry (a retry would pass the job's deadline, so the job is cancelled).",
            line.Message
        );
        Assert.Same(thrown, line.Exception);
    }

    [Fact]
    public async Task A_failure_the_worker_stops_before_handing_over_logs_once_that_the_job_is_reclaimed()
    {
        // The finalizer never plans this completion, so the stop writes the line the plan would have written.
        var harness = new WorkerExecutorHarness(maxAttempts: 3, failureCount: 1);
        var thrown = new InvalidOperationException("503 from the carrier");

        await harness.RunAndStopAtHandOffAsync((_, _) => throw thrown);

        Assert.Empty(harness.Submitted);
        var line = Assert.Single(harness.Log, entry => entry.Message.StartsWith("Handler for job", StringComparison.Ordinal));
        Assert.Equal(
            $"Handler for job (harness-job) ({harness.JobRef}) threw on attempt (2 of 3), and the worker stopped before writing the failure; the job is reclaimed after its lease expires.",
            line.Message
        );
        Assert.Same(thrown, line.Exception);
    }

    [Theory]
    [InlineData("timeout", "Handler for job (harness-job) ({ref}) exceeded its execution timeout.")]
    [InlineData("abort", "WorkerRuntime: job ({ref}) attempt aborted mid-flight; handler stopped cooperatively.")]
    [InlineData("input", "Input deserialization for job (harness-job) ({ref}) failed; transitioning the attempt to Failed.")]
    public async Task A_timed_out_aborted_or_unreadable_attempt_logs_the_job_by_its_ref(string failure, string expected)
    {
        var harness = new WorkerExecutorHarness(inputDeserializationThrows: failure == "input");

        await harness.RunAsync(
            async (_, ct) =>
            {
                if (failure == "timeout")
                {
                    harness.TimeOutAttempt();
                }
                else
                {
                    harness.AbortAttempt();
                }
                await Task.Delay(Timeout.Infinite, ct);
            }
        );

        Assert.Contains(harness.Log, entry =>
            entry.Message == expected.Replace("{ref}", harness.JobRef.ToString(), StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task A_service_that_throws_on_disposal_leaves_the_decided_outcome_standing()
    {
        var harness = new WorkerExecutorHarness(scopeDisposalThrows: true);

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Succeeded, outcome);
        Assert.True(harness.Completion.Succeeded);
        Assert.Contains(harness.Log, entry => entry.Message.Contains("disposing the attempt's services threw", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_completion_carries_the_alert_profile_the_worker_holds_as_it_lands()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync(
            (_, _) =>
            {
                harness.OverlayAlertProfile(AlertProfile.None);
                return Task.CompletedTask;
            }
        );

        Assert.Equal(RunOnceStatus.Succeeded, outcome);
        Assert.False(harness.Completion.AlertsEnabled);
    }
}

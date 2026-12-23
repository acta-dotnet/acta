using Xunit;

namespace Acta.Tests.Context;

/// <summary><c>ctx.EndsJob(ex)</c> answers whether the exception, left uncaught, ends the job, as the worker would land it.</summary>
public sealed class EndsJobTests
{
    public static TheoryData<Exception> EndTheJobOnAnyAttempt =>
        [
            new HandlerFailException("bad input"),
            new HandlerCancelException("superseded"),
            new SignalWaitTimeoutException("approval"),
            new StepInterruptedException("charge"),
            new StepFailedException("charge", "declined"),
            new NotSupportedException(),
            new NotImplementedException(),
            new JobFailedException(7, JobRef.New(), JobStatus.Failed),
            new ChildGroupException([]),
            new JobWaitTimeoutException(7, JobRef.New()),
            new JobResultMissingException(7, JobRef.New()),
        ];

    public static TheoryData<Exception> NeverEndTheJob =>
        [
            new SignalSuspendSignal("approval"),
            new SuspendSignal("cool-down", DateTime.UtcNow, reasonMessage: null),
            new RescheduleJobException(TimeSpan.FromMinutes(1)),
            new HandlerPauseException("hold"),
            new ExecutionFencedException("fenced"),
        ];

    [Theory]
    [MemberData(nameof(EndTheJobOnAnyAttempt))]
    public void An_exception_that_lands_terminal_ends_the_job_on_any_attempt(Exception exception) =>
        Assert.True(ContextThatThrew(exception).EndsJob(exception));

    [Theory]
    [MemberData(nameof(NeverEndTheJob))]
    public void A_wait_sleep_reschedule_pause_or_fence_never_ends_the_job(Exception exception) =>
        Assert.False(ContextThatThrew(exception, lastAttempt: true).EndsJob(exception));

    /// <summary>A context whose own call threw <paramref name="exception"/>, where it is control flow.</summary>
    private static RecordingJobContext ContextThatThrew(Exception exception, bool lastAttempt = false)
    {
        var ctx = new RecordingJobContext { LastAttempt = lastAttempt };
        if (exception is JobControlException control)
        {
            ctx.Own(control);
        }

        return ctx;
    }

    [Fact]
    public void Another_attempts_control_thrown_as_it_is_is_an_error_like_any_other()
    {
        var other = new RecordingJobContext();
        var fail = other.Own(new HandlerFailException("bad input"));
        var sleep = other.Own(new SuspendSignal("cool-down", DateTime.UtcNow, reasonMessage: null));

        // It ends this job only where any error would: on the last attempt. A control of its own changes nothing.
        var ctx = new RecordingJobContext();
        ctx.Own(new HandlerCancelException("superseded"));
        Assert.False(ctx.EndsJob(fail));
        Assert.True(new RecordingJobContext { LastAttempt = true }.EndsJob(sleep));
    }

    [Fact]
    public void A_retryable_error_ends_the_job_on_the_last_attempt_only()
    {
        var error = new InvalidOperationException("timeout");

        Assert.False(new RecordingJobContext().EndsJob(error));
        Assert.True(new RecordingJobContext { LastAttempt = true }.EndsJob(error));
    }

    [Fact]
    public void An_exception_around_a_control_this_attempt_threw_ends_the_job()
    {
        var ctx = new RecordingJobContext();
        var control = Assert.Throws<RescheduleJobException>(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)).GetAwaiter().GetResult());
        var wrapper = new InvalidOperationException("wrapped", control);

        Assert.True(ctx.EndsJob(wrapper));
        Assert.True(ctx.EndsJob(new AggregateException(control)));
        // A shared circuit breaker hands a job the exception another job's attempt opened it with.
        Assert.False(new RecordingJobContext().EndsJob(wrapper));
    }

    [Fact]
    public void An_exception_around_another_attempts_control_does_not_end_a_job_that_threw_its_own()
    {
        var other = new RecordingJobContext();
        var foreign = Assert.Throws<RescheduleJobException>(() => other.RescheduleAsync(TimeSpan.FromMinutes(1)).GetAwaiter().GetResult());
        var ctx = new RecordingJobContext();
        var own = Assert.Throws<RescheduleJobException>(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)).GetAwaiter().GetResult());

        Assert.False(ctx.EndsJob(new InvalidOperationException("The circuit is open.", foreign)));
        Assert.False(ctx.EndsJob(new AggregateException(own, foreign)));
        // Every control of the attempt is its own, not only the first it threw.
        var again = Assert.Throws<RescheduleJobException>(() => ctx.RescheduleAsync(TimeSpan.FromMinutes(2)).GetAwaiter().GetResult());
        Assert.True(ctx.EndsJob(new AggregateException(own, again)));
    }

    [Fact]
    public void A_cancelled_attempts_exception_never_ends_the_job()
    {
        using var attempt = new CancellationTokenSource();
        attempt.Cancel();

        Assert.False(
            new RecordingJobContext { Attempt = attempt, LastAttempt = true }.EndsJob(new OperationCanceledException(attempt.Token))
        );
    }
}

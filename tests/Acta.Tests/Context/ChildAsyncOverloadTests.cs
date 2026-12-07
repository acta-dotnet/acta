using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Overload resolution of <c>EnqueueChildAsync</c> and <c>CallChildAsync</c>: an input starts the child under its name
/// and parent, a generated call binds a form that takes the call, and a child's result is read or refused.
/// </summary>
public sealed class ChildAsyncOverloadTests
{
    private readonly record struct Probe;

    [Fact]
    public async Task CallChildAsync_of_an_input_starts_the_child_under_its_name_and_reports_success()
    {
        var ctx = new RecordingJobContext();

        var outcome = await ctx.CallChildAsync("reserve-inventory", new Probe());

        Assert.True(outcome.Succeeded);
        var options = Assert.Single(ctx.StartOptions);
        Assert.Equal("reserve-inventory", options.IdempotencyKey);
        Assert.Equal(ctx.JobId, options.ParentJobId);
    }

    // A call passed to an input-typed form would compile, with the call itself as the input, and fail at run time, so
    // each form that can take a call must win the overload resolution: the recording context notes which sink ran.
    [Fact]
    public async Task Every_form_given_a_call_starts_the_job_the_call_names()
    {
        var plain = new JobCall<Probe>(new JobContract("plain", "probe", JobPayloadFormat.None), new Probe());
        var typed = new JobCall<Probe, int>(new JobContract("typed", "probe", JobPayloadFormat.None), new Probe());
        var minute = TimeSpan.FromMinutes(1);
        (string Sink, Func<RecordingJobContext, Task> Call)[] forms =
        [
            ("call:plain/probe", c => c.EnqueueChildAsync("child", plain)),
            ("call:typed/probe", c => c.EnqueueChildAsync("child", typed)),
            ("call:plain/probe", c => c.CallChildAsync("child", plain)),
            ("call:plain/probe", c => c.CallChildAsync("child", plain, minute)),
            ("call:typed/probe", c => c.CallChildAsync("child", typed)),
            ("call:typed/probe", c => c.CallChildAsync("child", typed, minute)),
        ];

        foreach (var (sink, call) in forms)
        {
            var ctx = new RecordingJobContext { SeededChildResult = 42 };
            await call(ctx);
            Assert.Equal(sink, ctx.Events[0]);
            Assert.Equal("child", Assert.Single(ctx.StartOptions).IdempotencyKey);
        }
    }

    // A default call has no input either, so the check of the call comes first: the refusal names what is wrong, as
    // IJobs.EnqueueAsync's does, where a null-input error would point at an argument the caller never wrote.
    [Fact]
    public async Task A_default_call_is_refused_as_uninitialized_before_its_input_is_read()
    {
        var ctx = new RecordingJobContext();

        var thrown = await Assert.ThrowsAsync<ArgumentException>(() => ctx.EnqueueChildAsync("child", default(JobCall<string>)));

        Assert.Equal("The call is uninitialized (default); use the manifest's generated call.", thrown.Message);
        Assert.Empty(ctx.Events);
    }

    [Fact]
    public async Task A_call_of_a_job_with_a_result_answers_the_outcome_with_its_value()
    {
        var ctx = new RecordingJobContext { SeededChildResult = 42 };
        var call = new JobCall<Probe, int>(new JobContract("typed", "probe", JobPayloadFormat.None), new Probe());

        JobOutcome<int> outcome = await ctx.CallChildAsync("child", call);

        Assert.Equal(42, outcome.ValueOrThrow());
    }

    [Fact]
    public async Task A_child_result_read_returns_the_result_or_throws_and_the_try_read_says_which()
    {
        var stored = new RecordingJobContext { SeededChildResult = 0 };
        var none = new RecordingJobContext();
        var child = await none.EnqueueChildAsync("child", new Probe());

        // A stored zero is a result; a child that stored none is told apart by the Try read and refused by the other.
        Assert.Equal(0, await stored.GetChildResultAsync<int>(child));
        Assert.Equal((true, 0), await stored.TryGetChildResultAsync<int>(child));
        Assert.Equal((false, 0), await none.TryGetChildResultAsync<int>(child));

        // The refusal names the child by its ref, given the enqueue's answer or the ref itself.
        JobLookup[] lookups = [child, child.JobRef];
        foreach (var lookup in lookups)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => none.GetChildResultAsync<int>(lookup));
            Assert.Contains($"Child {child.JobRef} has no result", refused.Message, StringComparison.Ordinal);
        }

        // The enqueue's answer goes down as a lookup by id that carries the ref, so the read resolves nothing.
        Assert.Equal([JobLookupKind.JobId, JobLookupKind.JobId, JobLookupKind.JobRef], none.ChildResultReads.Select(read => read.Kind));
        Assert.All(none.ChildResultReads, read => Assert.Equal(child.JobRef, read.JobRef));
        Assert.Equal(child.JobId, none.ChildResultReads[0].JobId);

        var byKey = JobLookup.ByIdempotencyKey("billing", "order-7");
        await Assert.ThrowsAsync<ArgumentException>(() => none.TryGetChildResultAsync<int>(byKey));
        await Assert.ThrowsAsync<ArgumentException>(() => none.GetChildResultAsync<int>(byKey));
    }

    [Fact]
    public async Task Result_bearing_child_enqueue_returns_typed_handle_for_wait_and_result_reads()
    {
        var ctx = new RecordingJobContext { SeededChildResult = 99 };
        var call = new JobCall<Probe, int>(new JobContract("typed", "probe", JobPayloadFormat.None), new Probe());

        ChildJobHandle<int> child = await ctx.EnqueueChildAsync("compute", call);
        EnqueueJobResponse asBase = child;
        Assert.Equal(child.JobRef, asBase.JobRef);

        JobOutcome<int> waited = await ctx.WaitChildAsync(child);
        Assert.Equal(99, waited.ValueOrThrow());

        JobOutcome<int> bounded = await ctx.WaitChildAsync(child, TimeSpan.FromSeconds(5));
        Assert.Equal(99, bounded.ValueOrThrow());

        int result = await ctx.GetChildResultAsync(child);
        Assert.Equal(99, result);

        var (found, value) = await ctx.TryGetChildResultAsync(child);
        Assert.True(found);
        Assert.Equal(99, value);

        var group = await ctx.WaitChildrenAsync([child]);
        Assert.True(group.Succeeded);
    }
}

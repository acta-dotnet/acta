using System.Collections.Concurrent;
using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Scenarios;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Telemetry;

/// <summary>
/// The trace spec's own collection, with parallelization off, which xUnit runs after every parallel one: a listener on
/// the <c>Acta</c> activity source is the whole process's, and while it listens an enqueue of any test stores a traceparent.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JobTraceAlone
{
    public const string Name = "job-trace";
}

/// <summary>
/// What a job leaves on the <c>Acta</c> activity source, on every provider: the stored traceparent is a row's, and the
/// children that inherit it do so in SQL.
/// </summary>
[ConformanceSpec(
    "telemetry.job-trace",
    "A job's enqueue, attempts and steps are spans of one trace",
    Area = "Telemetry",
    Contract = "With a listener on the Acta activity source, a job's enqueue, attempts and steps are spans of one trace, linked by the traceparent its correlation key stores."
)]
[Collection(JobTraceAlone.Name)]
[Deploys("trace-parent", "trace-leaf", "trace-failing-step")]
public sealed class JobTraceSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<JobTraceSpec>>
{
    [Fact(
        DisplayName = "A root job stores its enqueue span's traceparent, and its attempt, its step and its child's attempt join that trace"
    )]
    public async Task A_job_tree_is_one_trace()
    {
        var ct = TestContext.Current.CancellationToken;
        using var spans = new Spans();

        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-parent"), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single((await Jobs.ListAsync(new ListJobsQuery(Parent: parent.JobRef), ct)).Items);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(child.JobId, ct));

        var enqueue = spans.Single("enqueue trace-parent");
        Assert.Equal(ActivityKind.Producer, enqueue.Kind);
        Assert.Equal(default, enqueue.ParentSpanId);
        AssertJob(enqueue, parent.JobRef, "trace-parent");
        Assert.Equal(enqueue.Id, (await Jobs.GetAsync(parent.JobRef, ct))!.CorrelationKey);
        Assert.Equal(enqueue.Id, child.CorrelationKey);

        var execute = spans.Single("execute trace-parent");
        Assert.Equal(ActivityKind.Consumer, execute.Kind);
        Assert.Equal(enqueue.TraceId, execute.TraceId);
        Assert.Equal(enqueue.SpanId, execute.ParentSpanId);
        AssertJob(execute, parent.JobRef, "trace-parent");
        Assert.Equal(1L, execute.GetTagItem("acta.execution.number"));
        Assert.Equal("succeeded", execute.GetTagItem("acta.outcome"));
        Assert.Equal(ActivityStatusCode.Unset, execute.Status);

        var step = spans.Single("step prepare");
        Assert.Equal(ActivityKind.Internal, step.Kind);
        Assert.Equal(execute.SpanId, step.ParentSpanId);
        AssertJob(step, parent.JobRef, "trace-parent");
        Assert.Equal("prepare", step.GetTagItem("acta.step.name"));

        var childEnqueue = spans.Single("enqueue trace-leaf");
        Assert.Equal(execute.SpanId, childEnqueue.ParentSpanId);
        AssertJob(childEnqueue, child.JobRef, "trace-leaf");

        var childExecute = spans.Single("execute trace-leaf");
        Assert.Equal(enqueue.TraceId, childExecute.TraceId);
        Assert.Equal(enqueue.SpanId, childExecute.ParentSpanId);
    }

    [Fact(DisplayName = "A child of a job that has no correlation key stores its own enqueue span's traceparent")]
    public async Task A_child_of_a_job_with_no_key_starts_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        // Enqueued before anything listens, as a schedule's job is: it stores no key.
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-parent"), ct);
        using var spans = new Spans();

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single((await Jobs.ListAsync(new ListJobsQuery(Parent: parent.JobRef), ct)).Items);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(child.JobId, ct));

        Assert.Null((await Jobs.GetAsync(parent.JobRef, ct))!.CorrelationKey);
        var execute = spans.Single("execute trace-parent");
        Assert.Equal(default, execute.ParentSpanId);

        var childEnqueue = spans.Single("enqueue trace-leaf");
        Assert.Equal(execute.SpanId, childEnqueue.ParentSpanId);
        Assert.Equal(childEnqueue.Id, child.CorrelationKey);
        Assert.Equal(childEnqueue.SpanId, spans.Single("execute trace-leaf").ParentSpanId);
    }

    [Fact(DisplayName = "A job enqueued with its own correlation key keeps it, and its attempt starts a trace of its own")]
    public async Task A_callers_own_key_wins()
    {
        var ct = TestContext.Current.CancellationToken;
        using var spans = new Spans();
        using var caller = new Activity("caller").Start();
        var key = Unique("order");

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-leaf", CorrelationKey: key), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));

        Assert.Equal(key, (await Jobs.GetAsync(job.JobRef, ct))!.CorrelationKey);
        Assert.Equal(caller.SpanId, spans.Single("enqueue trace-leaf").ParentSpanId);
        // Neither the caller's trace nor the activity the worker ran under: the test's own, here.
        var execute = spans.Single("execute trace-leaf");
        Assert.Equal(default, execute.ParentSpanId);
        Assert.NotEqual(caller.TraceId, execute.TraceId);
    }

    [Fact(DisplayName = "A step that fails marks its span and its attempt's span Error, each with the exception")]
    public async Task A_failed_step_marks_its_span_and_the_attempts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var spans = new Spans();

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-failing-step"), ct);
        await Runtime.RunOnceAsync(job, ct);

        var step = spans.Single("step charge");
        Assert.Equal(ActivityStatusCode.Error, step.Status);
        Assert.Equal("card declined", step.StatusDescription);
        Assert.Contains(step.Events, e => e.Name == "exception");

        var execute = spans.Single("execute trace-failing-step");
        Assert.Equal("failed", execute.GetTagItem("acta.outcome"));
        Assert.Equal(ActivityStatusCode.Error, execute.Status);
        Assert.Contains(execute.Events, e => e.Name == "exception");
    }

    [Theory(DisplayName = "A step refused because its result type has no JSON metadata leaves no span, and its attempt's span is Error")]
    [InlineData(JsonMetadataManifest.StepProbe)]
    [InlineData(JsonMetadataManifest.AtMostOnceProbe)]
    public async Task A_refused_step_leaves_no_span(string probe)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var build = BuildProvider<JsonMetadataManifest>("no-metadata", JsonMetadataProbes.AddSerializer);
        var runtime = build.GetServices<WorkerRuntime>().Single();
        await CatalogTestOps.DeployAndStartAsync(build, runtime, ct);
        using var spans = new Spans();

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Failed, await runtime.RunOnceAsync(job, ct));

        Assert.Empty(spans.Named("step charge"));
        var execute = spans.Single($"execute {probe}");
        Assert.Equal(ActivityStatusCode.Error, execute.Status);
        Assert.Contains("its body was not run", execute.StatusDescription, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A batch is one span, named for the job its rows share, whose traceparent every row stores")]
    public async Task A_batch_is_one_span()
    {
        var ct = TestContext.Current.CancellationToken;
        using var spans = new Spans();

        var batch = await Jobs.EnqueueJobsAsync(
            [new EnqueueJobRequest(TestNamespace, "trace-leaf"), new EnqueueJobRequest(TestNamespace, "trace-leaf")],
            ct
        );

        var enqueue = spans.Single("enqueue trace-leaf");
        Assert.Equal(2, enqueue.GetTagItem("acta.job.count"));
        Assert.Null(enqueue.GetTagItem("acta.job.ref"));
        foreach (var job in batch.Jobs)
        {
            Assert.Equal(enqueue.Id, (await Jobs.GetAsync(job.JobRef, ct))!.CorrelationKey);
        }
    }

    [Fact(
        DisplayName = "A job staged in an outbox stores its caller's traceparent, and the relay's enqueue of it leaves no span of its own"
    )]
    public async Task A_staged_job_runs_under_its_callers_span()
    {
        var ct = TestContext.Current.CancellationToken;
        using var spans = new Spans();
        string? staged;
        ActivitySpanId callerSpan;
        using (var caller = new Activity("caller").Start())
        {
            callerSpan = caller.SpanId;
            staged = OutboxStaging.Stage(new EnqueueJobRequest(TestNamespace, "trace-leaf")).CorrelationKey;
            Assert.Equal(caller.Id, staged);
        }

        // As the relay enqueues it: later, outside the caller's trace, with the key the record stored.
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-leaf", CorrelationKey: staged), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));

        Assert.Empty(spans.Named("enqueue trace-leaf"));
        Assert.Equal(callerSpan, spans.Single("execute trace-leaf").ParentSpanId);
    }

    [Fact(DisplayName = "A system job's attempt and its steps leave no span")]
    public void A_system_job_leaves_no_span()
    {
        using var spans = new Spans();

        Assert.Null(JobTrace.StartExecute(ClaimTestOps.Claimed(), TestNamespace, "sys.outbox"));
        Assert.Null(JobTrace.StartStep(JobRef.New(), TestNamespace, "sys.outbox", "relay"));
    }

    [Fact(DisplayName = "With no listener on the source, an enqueue inside a trace stores no correlation key")]
    public async Task With_no_listener_nothing_is_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        using var caller = new Activity("caller").Start();

        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "trace-leaf"), ct);

        Assert.Null((await Jobs.GetAsync(job.JobRef, ct))!.CorrelationKey);
        Assert.Null(OutboxStaging.Stage(new EnqueueJobRequest(TestNamespace, "trace-leaf")).CorrelationKey);
    }

    private void AssertJob(Activity span, JobRef job, string jobName)
    {
        Assert.Equal(job.ToString(), span.GetTagItem("acta.job.ref"));
        Assert.Equal(jobName, span.GetTagItem("acta.job.name"));
        Assert.Equal(TestNamespace, span.GetTagItem("acta.namespace"));
    }

    /// <summary>Every span the <c>Acta</c> source ends while this listens, each sampled.</summary>
    private sealed class Spans : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _ended = new();
        private readonly ActivityListener _listener;

        public Spans()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Acta",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _ended.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity Single(string name) => Assert.Single(Named(name));

        public IReadOnlyList<Activity> Named(string name) => [.. _ended.Where(span => span.DisplayName == name)];

        public void Dispose() => _listener.Dispose();
    }
}

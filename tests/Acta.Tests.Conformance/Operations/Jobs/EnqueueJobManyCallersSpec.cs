using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// More callers enqueue one job each than Acta writes at once. The first callers are held just before their
/// statement, so the rest wait for a writer, and when one writer is let through, one batch statement stores them.
/// Each caller is still answered with its own job: the correlation key it gave is on the row whose id and ref it got
/// back.
/// </summary>
[ConformanceSpec(
    "enqueue-job.many-callers",
    "Single enqueues that wait for a writer share one batch statement",
    Area = "Enqueue",
    Contract = "Single enqueues that wait for a writer are stored together by one batch statement, and each caller is answered with the id and ref of its own job."
)]
[Deploys("add-numbers")]
public sealed class EnqueueJobManyCallersSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<EnqueueJobManyCallersSpec>>
{
    private const int Waiting = 8;

    protected override bool RunAsWorker => true;

    [Fact(DisplayName = "Jobs that wait for a writer are stored by one batch statement, and each caller gets the job that carries its key")]
    public async Task Jobs_that_wait_for_a_writer_are_stored_by_one_batch_statement()
    {
        var ct = TestContext.Current.CancellationToken;
        var writerCount = EnqueueJobHandler.DefaultMaxWritersFor(Db.Provider);
        var releaseOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var everyWriterBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (held, batches) = (0, 0);
        var session = new HookedSession(Db, async operation =>
        {
            if (operation == "EnqueueJobs")
            {
                Interlocked.Increment(ref batches);
            }
            else if (operation == "EnqueueJob")
            {
                var writer = Interlocked.Increment(ref held);
                if (writer == writerCount)
                {
                    everyWriterBusy.TrySetResult();
                }
                await (writer == 1 ? releaseOne : releaseRest).Task.WaitAsync(SpecWaits.Gate, ct);
            }
        });
        var wakeup = Services.GetRequiredService<WorkerWakeupPublisher>();
        var options = Services.GetRequiredService<IOptions<JobsOptions>>();
        var enqueueJob = new EnqueueJobHandler(session, wakeup, options);
        var jobs = ActivatorUtilities.CreateInstance<JobsOperations>(
            Services,
            enqueueJob,
            new EnqueueJobsHandler(enqueueJob, session, wakeup, options)
        );
        string[] keys = [.. Enumerable.Range(0, writerCount + Waiting).Select(caller => Unique($"caller-{caller}"))];
        Task<JobHandle> EnqueueAsync(string key) =>
            jobs.EnqueueAsync(
                new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)), CorrelationKey: key),
                ct
            );

        Task<JobHandle>[] writers = [.. keys[..writerCount].Select(EnqueueAsync)];
        await everyWriterBusy.Task.WaitAsync(SpecWaits.Gate, ct);
        Task<JobHandle>[] waiting = [.. keys[writerCount..].Select(EnqueueAsync)];

        // The one writer that finishes hands its place to the job waiting longest, which takes the rest with it.
        releaseOne.SetResult();
        await Task.WhenAll(waiting).WaitAsync(SpecWaits.Gate, ct);
        Assert.Equal((writerCount, 1), (Volatile.Read(ref held), Volatile.Read(ref batches)));
        releaseRest.SetResult();
        var handles = await Task.WhenAll([.. writers, .. waiting]).WaitAsync(SpecWaits.Gate, ct);

        for (var caller = 0; caller < handles.Length; caller++)
        {
            var job = await ReadJobAsync(handles[caller].JobId, ct);
            Assert.Equal(keys[caller], job.CorrelationKey);
            Assert.Equal(handles[caller].JobRef.Value, job.JobRef);
            Assert.Equal(JobStatusCode.Ready, job.Status);
        }
    }
}

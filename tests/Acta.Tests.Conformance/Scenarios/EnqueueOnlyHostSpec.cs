using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for an enqueue-only host: a host that runs no worker enqueues a typed input and a generated call, and the
/// namespace's worker, the test base's host, executes the rows. The host overrides the test manifest's namespace with the
/// per-test one, as the worker's host does; a production host routes by the namespace the manifest declares.
/// </summary>
[ConformanceSpec(
    "typed-enqueue.enqueue-only",
    "An enqueue-only host typed-enqueues without running a worker",
    Area = "Enqueue",
    Contract = "A host with no worker enqueues a typed input or a generated call by the manifest's jobs, and the namespace's worker completes it."
)]
[Deploys("add-numbers")]
public sealed class EnqueueOnlyHostSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<EnqueueOnlyHostSpec>>
{
    protected override bool RunAsWorker => true;

    [Fact(DisplayName = "An enqueue-only host enqueues an input and a call, hosts no worker, and the worker executes its rows")]
    public async Task Enqueue_only_host_enqueues_and_the_worker_executes()
    {
        var ct = TestContext.Current.CancellationToken;

        // A separate provider against the same schema, with no worker of its own.
        var services = new ServiceCollection();
        services.UseActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<TestJobsManifest>(TestNamespace);
        });
        await using var enqueueHost = services.BuildServiceProvider(validateScopes: true);

        Assert.Empty(enqueueHost.GetServices<WorkerRuntime>());

        var jobs = enqueueHost.GetRequiredService<IJobs>();
        var outcome = await jobs.EnqueueAsync(new AddNumbers(2, 3), o => o.IdempotencyKey("enqueue-only-typed-1"), ct);
        Assert.Equal(EnqueueJobAction.Inserted, outcome.Action);

        var again = await jobs.EnqueueAsync(
            TestJobsManifest.AddNumbers(new AddNumbers(2, 3)),
            o => o.IdempotencyKey("enqueue-only-typed-1"),
            ct
        );
        Assert.Equal(EnqueueJobAction.Deduplicated, again.Action);
        Assert.Equal(outcome.JobId, again.JobId);

        // The real worker (the test-base host) claims and completes the enqueue.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(outcome, ct));
        var result = await Jobs.GetResultAsync<AddNumbersResult>(outcome, ct);
        Assert.Equal(5, result.Sum);
    }
}

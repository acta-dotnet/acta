using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// Conformance for multi-worker-per-process registration. Three <c>j.AddWorker(...)</c> calls in one process
/// register three workers - each owning its own namespace and manifest catalog - and each claims and runs
/// jobs only in its own namespace. Proves the per-worker fan-out (one runtime trio per <c>AddWorker</c>).
/// </summary>
[ConformanceSpec(
    "multi-worker.registration",
    "Three Run calls register three workers isolated per namespace",
    Area = "Workers",
    Contract = "Three Run calls in one process register three workers each owning its own namespace and manifest catalog and each claims and runs jobs only in its namespace."
)]
[Deploys("add-numbers")]
public sealed class MultiWorkerRegistrationSpec : ActaTestBase<ConformanceFixture>
{
    private string[] Namespaces => [Unique("mw-a"), Unique("mw-b"), Unique("mw-c")];

    private IJobs Jobs => Services.GetRequiredService<IJobs>();

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.UseActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            // A container overrides a manifest's namespace once, so each worker runs a manifest type of its own.
            Run<JobsOf<MultiWorkerRegistrationSpec>>(j, Namespaces[0]);
            Run<CopyOf<JobsOf<MultiWorkerRegistrationSpec>>>(j, Namespaces[1]);
            Run<CopyOf<CopyOf<JobsOf<MultiWorkerRegistrationSpec>>>>(j, Namespaces[2]);
        });

        static void Run<TManifest>(IActaBuilder j, string ns)
            where TManifest : class, IJobManifest => j.OverrideNamespace<TManifest>(ns).AddWorker<TManifest>(w => w.OwnerTeam = "test");
    }

    protected override async ValueTask AfterInitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await CatalogTestOps.DeployAsync(Services, ct);
        foreach (var runtime in Services.GetServices<WorkerRuntime>())
        {
            await runtime.InitializeAsync(ct);
        }
    }

    [Fact(DisplayName = "Three workers register, each owning one namespace and running jobs only in its own namespace")]
    public async Task ThreeWorkers_EachClaimAndRunOnlyInTheirOwnNamespace()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtimes = Services.GetServices<WorkerRuntime>().ToList();
        Assert.Equal(3, runtimes.Count);

        foreach (var ns in Namespaces)
        {
            var runtime = runtimes.Single(r => r.RegisteredNamespaceIds.ContainsKey(ns));
            var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(ns, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

            Assert.Equal(RunOnceStatus.Completed, await runtime.RunOnceAsync(enqueued, ct));
            Assert.Equal(JobStatusCode.Succeeded, (await Jobs.GetStatusAsync(JobLookup.ById(enqueued.JobId), ct))?.Status);
        }
    }
}

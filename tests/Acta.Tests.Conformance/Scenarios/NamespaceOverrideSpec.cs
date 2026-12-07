using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

[ConformanceSpec(
    "testing.namespace-override",
    "A namespace override lets test hosts share a schema and run only their own jobs",
    Area = "Testing",
    Contract = "A host that overrides a manifest's namespace runs its worker and enqueues its calls and inputs there, so hosts on one schema each run only their own jobs."
)]
[Deploys("add-numbers")]
public sealed class NamespaceOverrideSpec : ActaTestBase<ConformanceFixture>
{
    [Fact(DisplayName = "Two hosts on one schema, each with its own override, each run only the job it enqueued")]
    public async Task Two_hosts_on_one_schema_each_run_only_their_own_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Unique("first");
        var second = Unique("second");
        await using var firstHost = await StartHostAsync(first, ct);
        await using var secondHost = await StartHostAsync(second, ct);

        var called = await firstHost.Jobs.EnqueueAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), ct: ct);
        var typed = await secondHost.Jobs.EnqueueAsync(new AddNumbers(3, 4), ct: ct);

        Assert.Equal(ActaRunStatus.Completed, await RunNextAsync(firstHost, first, ct));
        Assert.Equal(JobStatusCode.Ready, (await secondHost.Jobs.GetStatusAsync(typed, ct))?.Status);
        Assert.Equal(ActaRunStatus.Completed, await RunNextAsync(secondHost, second, ct));
        Assert.Equal(ActaRunStatus.NothingClaimed, await firstHost.RunOnceAsync(first, ct));
        Assert.Equal((first, 3), ((await firstHost.Jobs.GetAsync(called, ct))!.JobNamespace, (await called.GetResultAsync(ct)).Sum));
        Assert.Equal(
            (second, 7),
            ((await secondHost.Jobs.GetAsync(typed, ct))!.JobNamespace, (await typed.GetResultAsync<AddNumbersResult>(ct)).Sum)
        );
    }

    /// <summary>Ticks the namespace claim until one claims a row, and answers that tick's outcome.</summary>
    private static Task<ActaRunStatus> RunNextAsync(IActaTestHost host, string jobNamespace, CancellationToken ct) =>
        SpecWaits.RepeatUntilAsync(() => host.RunOnceAsync(jobNamespace, ct), outcome => outcome != ActaRunStatus.NothingClaimed, ct);

    private Task<IActaTestHost> StartHostAsync(string jobNamespace, CancellationToken ct) =>
        ActaTestHost.StartAsync(
            (j, schema) =>
            {
                Fixture.ApplyProvider(j, schema);
                j.OverrideNamespace<JobsOf<NamespaceOverrideSpec>>(jobNamespace);
                j.OverrideNamespace<TestJobsManifest>(jobNamespace);
                j.AddWorker<JobsOf<NamespaceOverrideSpec>>(w =>
                {
                    w.OwnerTeam = "test";
                    w.Description = GetType().FullName;
                });
            },
            new ActaTestHostOptions
            {
                Schema = Schema.SchemaName,
                ConfigureServices = static services => services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false),
            },
            ct
        );
}

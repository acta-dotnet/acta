using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for cross-namespace children: a handler starts a child in another namespace and the
/// child's terminal landing releases the waiting parent across the namespace boundary.
/// </summary>
[ConformanceSpec(
    "child-jobs.cross-namespace",
    "A child started in another namespace releases its waiting parent",
    Area = "ChildJobs",
    Contract = "EnqueueChildAsync targets any namespace and the child's terminal landing releases the waiting parent across the namespace boundary."
)]
[Deploys("job-child-echo", "job-parent-cross-namespace")]
public sealed class ChildJobCrossNamespaceSpec : ActaTestBase<ConformanceFixture>
{
    private WorkerRuntime _parentRuntime = null!;
    private WorkerRuntime _childRuntime = null!;

    private IJobs Jobs => Services.GetRequiredService<IJobs>();

    private string ChildNamespace => DeriveChildNamespace(TestNamespace);

    // The generated test namespace can already sit at the 64-char identifier cap; shorten before
    // suffixing so the sibling namespace stays valid kebab.
    private static string DeriveChildNamespace(string testNamespace) =>
        testNamespace[..Math.Min(testNamespace.Length, 60)].TrimEnd('-') + "-b";

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<JobsOf<ChildJobCrossNamespaceSpec>>(testNamespace);
            j.AddWorker<JobsOf<ChildJobCrossNamespaceSpec>>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName;
            });
            j.OverrideNamespace<CopyOf<JobsOf<ChildJobCrossNamespaceSpec>>>(DeriveChildNamespace(testNamespace));
            j.AddWorker<CopyOf<JobsOf<ChildJobCrossNamespaceSpec>>>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName;
            });
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
    }

    protected override async ValueTask AfterInitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var runtimes = Services.GetServices<WorkerRuntime>().ToArray();
        await CatalogTestOps.DeployAsync(Services, ct);
        foreach (var runtime in runtimes)
        {
            await runtime.InitializeAsync(ct);
        }

        _parentRuntime = runtimes.Single(r => r.RegisteredNamespaceIds.ContainsKey(TestNamespace));
        _childRuntime = runtimes.Single(r => r.RegisteredNamespaceIds.ContainsKey(ChildNamespace));
    }

    [Fact(DisplayName = "A child completing in another namespace carries the parent link and releases the waiting parent")]
    public async Task Child_in_another_namespace_releases_the_waiting_parent()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-cross-namespace", JobPayload.Json(new CrossNamespaceStart(ChildNamespace))),
            ct
        );

        Assert.Equal(RunOnceStatus.Suspended, await _parentRuntime.RunOnceAsync(parent, ct));

        var child = await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).SingleOrDefaultAsync(ct);
        Assert.NotNull(child);
        Assert.Equal(_childRuntime.RegisteredNamespaceIds[ChildNamespace], child!.NamespaceId);
        Assert.Equal(parent.JobId, child.LineageRootJobId);

        Assert.Equal(RunOnceStatus.Succeeded, await _childRuntime.RunOnceAsync(child.Id, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await _parentRuntime.RunOnceAsync(parent, ct));
        var outcome = await Jobs.GetResultAsync<ChildOutcomeEntry>(parent, ct);
        Assert.True(outcome.Succeeded);
        Assert.Equal(child.Id, outcome.ChildJobId);
    }
}

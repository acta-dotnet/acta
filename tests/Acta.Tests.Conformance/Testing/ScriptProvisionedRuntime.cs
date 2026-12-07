using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Runs work on a schema the published provisioning script built, through a host that leaves
/// <c>MigrateOnStartup</c> false: the production shape, where the application principal has
/// no DDL and the startup preflight is the only schema code that runs. Shared by the three
/// provision-script specs.
/// </summary>
public static class ScriptProvisionedRuntime
{
    private const string Namespace = "provision-script";

    /// <summary>Enqueues one add-numbers job, drives it to its result, and returns its reference.</summary>
    public static async Task<JobRef> RunJobAsync<TSpec>(
        Action<IActaBuilder, string> applyProvider,
        string schema,
        int left,
        int right,
        CancellationToken ct
    )
    {
        await using var host = await StartAsync<TSpec>(applyProvider, schema, ct);
        var enqueued = await host.Jobs.EnqueueAsync(new AddNumbers(left, right), ct: ct);
        Assert.Equal(ActaRunStatus.Completed, await host.RunOnceAsync(enqueued, ct));
        Assert.Equal(
            new AddNumbersResult(left + right),
            await host.Jobs.GetResultAsync<AddNumbersResult>(JobLookup.ByRef(enqueued.JobRef), ct)
        );
        return enqueued.JobRef;
    }

    /// <summary>Asserts that a job run earlier still reads back as succeeded with its result.</summary>
    public static async Task AssertSucceededAsync<TSpec>(
        Action<IActaBuilder, string> applyProvider,
        string schema,
        JobRef job,
        int sum,
        CancellationToken ct
    )
    {
        await using var host = await StartAsync<TSpec>(applyProvider, schema, ct);
        Assert.Equal(JobStatusCode.Succeeded, (await host.Jobs.GetStatusAsync(JobLookup.ByRef(job), ct))?.Status);
        Assert.Equal(new AddNumbersResult(sum), await host.Jobs.GetResultAsync<AddNumbersResult>(JobLookup.ByRef(job), ct));
    }

    private static Task<IActaTestHost> StartAsync<TSpec>(Action<IActaBuilder, string> applyProvider, string schema, CancellationToken ct) =>
        ActaTestHost.StartAsync(
            (j, s) =>
            {
                applyProvider(j, s);
                j.OverrideNamespace<JobsOf<TSpec>>(Namespace);
                j.OverrideNamespace<TestJobsManifest>(Namespace);
                j.AddWorker<JobsOf<TSpec>>(w =>
                {
                    w.OwnerTeam = "test";
                    w.Description = nameof(ScriptProvisionedRuntime);
                });
            },
            new ActaTestHostOptions
            {
                Schema = schema,
                ConfigureServices = services => services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false),
            },
            ct
        );
}

using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Base for WorkerRuntime-level specs. Declares a worker for <typeparamref name="TManifest"/> under the per-test
/// namespace, which overrides the one it declares, then deploys that catalog and calls
/// <see cref="WorkerRuntime.InitializeAsync"/> in <see cref="AfterInitializeAsync"/>. The poll loop
/// (<see cref="WorkerRuntime.RunLoopAsync"/>) is opt-in - catalog tests only need the deploy and
/// <see cref="WorkerRuntime.InitializeAsync"/>; execution specs call <see cref="WorkerRuntime.RunOnceAsync"/>
/// directly to drive one tick.
/// </summary>
public abstract class ActaRuntimeTestBase<TFixture, TManifest> : ActaTestBase<TFixture>
    where TFixture : IConformanceFixture, new()
    where TManifest : class, IJobManifest
{
    internal WorkerRuntime Runtime { get; private set; } = null!;

    protected IJobs Jobs => Services.GetRequiredService<IJobs>();

    /// <summary>
    /// When <c>true</c> (default), the test base runs a worker for <typeparamref name="TManifest"/> in <c>TestNamespace</c>
    /// so the runtime writes a <c>workers</c> row on <c>InitializeAsync</c> and <c>RunOnceAsync</c> is callable.
    /// Override to <c>false</c> in enqueue-only specs.
    /// </summary>
    protected virtual bool RunAsWorker => true;

    /// <summary>
    /// Whether the deploy writes the system recurring slots (<c>sys.alerts</c> /
    /// <c>sys.retention</c>) into this test's namespace. Default <c>false</c>:
    /// tests drive their own enqueued probe, and a due framework slot would otherwise race
    /// <see cref="WorkerRuntime.RunOnceAsync(string, System.Threading.CancellationToken)"/> for the
    /// claim. Specs that assert system-job behavior override to <c>true</c>.
    /// </summary>
    protected virtual bool RunSystemJobs => false;

    /// <summary>
    /// When <c>true</c> (default), the manifest's seeded schedules are parked a day out after
    /// <c>InitializeAsync</c>. Schedules seed their cursor and next evaluation at the next cron boundary, so any
    /// test that straddles that instant would see the admitter fire their slots and contaminate
    /// namespace-wide claim, drain, and overview assertions. Schedule specs that assert real
    /// firing/cursor behavior override to <c>false</c>.
    /// </summary>
    protected virtual bool ParkScheduleSlots => true;

    /// <summary>What a spec puts in the database before its catalog deploys, such as the catalog calendars its schedules bind.</summary>
    protected virtual ValueTask BeforeWorkerStartAsync(CancellationToken ct) => ValueTask.CompletedTask;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            if (RunAsWorker)
            {
                j.OverrideNamespace<TManifest>(testNamespace);
                j.AddWorker<TManifest>(w =>
                {
                    w.OwnerTeam = "test";
                    w.Description = GetType().FullName;
                });
                if (typeof(TManifest).IsGenericType && typeof(TManifest).GetGenericTypeDefinition() == typeof(JobsOf<>))
                {
                    // A typed enqueue of a test job would find it both here and in the namespace the test manifest
                    // declares, so the host moves the whole test manifest here: every test job routes here, and only the
                    // ones the spec names are deployed.
                    j.OverrideNamespace<TestJobs.TestJobsManifest>(testNamespace);
                }
            }
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = RunSystemJobs);
    }

    protected override async ValueTask AfterInitializeAsync()
    {
        if (!RunAsWorker)
        {
            return;
        }
        Runtime = Services.GetServices<WorkerRuntime>().Single();
        // The base resolves its runtime here rather than through ActaTestHost, so the probe that stops
        // the run-once helper waiting out its budget on an unclaimable row is attached here as well.
        Runtime.AttachClaimabilityProbe(Services);
        var ct = TestContext.Current.CancellationToken;
        await BeforeWorkerStartAsync(ct);
        await CatalogTestOps.DeployAndStartAsync(Services, Runtime, ct);

        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var slots = (await Db.From<JobEntity>().Where(j => j.NamespaceId == namespaceId && j.Kind == JobKind.Permanent).ToListAsync(ct))
            .Select(j => j.Id)
            .ToList();
        if (ParkScheduleSlots && slots.Count > 0)
        {
            // Addressed by job id, so every write seeks: a filter on namespace and status reaches no
            // filtered index through the test query layer's parameters, and scans the whole shared schema.
            var parked = DateTime.UtcNow.AddDays(1);
            var slotKeys = slots.ConvertAll(id => (long?)id);
            var scheduleIds = (await Db.From<ScheduleEntity>().Where(s => slotKeys.Contains(s.JobId)).ToListAsync(ct))
                .Select(s => s.Id)
                .ToList();
            await Db.From<ScheduleStateEntity>()
                .Where(s => scheduleIds.Contains(s.Id) && s.NextOccurrenceAtUtc != null)
                .UpdateOnlyAsync(() => new ScheduleStateEntity { NextOccurrenceAtUtc = parked, NextEvaluationAtUtc = parked }, ct);
            await Db.From<JobStateEntity>()
                .Where(r => slots.Contains(r.Id) && r.Status == JobStatus.Ready)
                .UpdateOnlyAsync(() => new JobStateEntity { NextRunAtUtc = parked }, ct);
        }
    }

    /// <summary>
    /// Another build's process for a rolling-deploy spec: its own DI container, its own worker row, and its own
    /// manifest, against the shared schema and namespace. Its catalog is written only when the spec deploys it.
    /// <paramref name="configure"/> adds what its host registers beside Acta.
    /// </summary>
    protected ServiceProvider BuildProvider<TBuildManifest>(string tag, Action<IServiceCollection>? configure = null)
        where TBuildManifest : class, IJobManifest
    {
        var services = new ServiceCollection();
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<TBuildManifest>(TestNamespace);
            j.AddWorker<TBuildManifest>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName + ":" + tag;
            });
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>
    /// One heartbeat pass the store answered, for a spec that asserts what a beat does: an unanswered pass changes
    /// nothing (<see cref="WorkerHeartbeat.TickAsync(CancellationToken)"/>).
    /// </summary>
    protected Task RunAnsweredHeartbeatAsync(CancellationToken ct) => UntilAnsweredAsync(Runtime.RunHeartbeatOnceAsync, ct);

    /// <summary>
    /// Overrides <paramref name="jobName"/>'s alert profile as an operator does, then runs an answered heartbeat: the
    /// override reaches the completions through the worker's descriptor, which the beat overlays.
    /// </summary>
    protected async Task OverrideAlertProfileAsync(string jobName, AlertProfile profile, CancellationToken ct)
    {
        var definition = await Jobs.Definitions.GetAsync(TestNamespace, jobName, ct);
        await Jobs.Definitions.UpdateOverridesAsync(
            TestNamespace,
            jobName,
            definition!.Version,
            new DefinitionPolicyOverrides(AlertProfile: profile),
            ct: ct
        );
        await RunAnsweredHeartbeatAsync(ct);
    }

    /// <summary>Repeats <paramref name="pass"/>, a heartbeat pass that reports whether the store answered, until one is.</summary>
    protected static async Task UntilAnsweredAsync(Func<CancellationToken, Task<bool>> pass, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!await pass(ct).WaitAsync(SpecWaits.Gate, ct))
        {
            Assert.True(waited.Elapsed < SpecWaits.Gate, $"no heartbeat pass was answered in {SpecWaits.Gate.TotalSeconds} s");
            await Task.Delay(25, ct);
        }
    }

    /// <summary>
    /// Ticks <paramref name="runtime"/>'s claim of <paramref name="jobNamespace"/> (the path its exclusions filter) until
    /// <paramref name="settled"/> holds, and returns what each tick that claimed answered; <paramref name="state"/>, when
    /// given, describes what the failure reports. An empty tick is not the end: the claim skips a row another transaction
    /// holds, so the next tick can still take it.
    /// </summary>
    private protected static async Task<IReadOnlyList<RunOnceStatus>> TickUntilAsync(
        WorkerRuntime runtime,
        string jobNamespace,
        Func<Task<bool>> settled,
        CancellationToken ct,
        Func<string>? state = null
    )
    {
        var outcomes = new List<RunOnceStatus>();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!await settled())
        {
            Assert.True(
                elapsed.Elapsed < SpecWaits.Converge,
                $"the namespace did not settle in {SpecWaits.Converge.TotalSeconds} s: {state?.Invoke() ?? string.Join(", ", outcomes)}."
            );
            var outcome = await runtime.RunOnceAsync(jobNamespace, ct);
            if (outcome == RunOnceStatus.NothingClaimed)
            {
                await Task.Delay(25, ct);
            }
            else
            {
                outcomes.Add(outcome);
            }
        }

        return outcomes;
    }

    /// <inheritdoc cref="TickUntilAsync(WorkerRuntime, string, Func{Task{bool}}, CancellationToken)"/>
    private protected Task<IReadOnlyList<RunOnceStatus>> TickUntilAsync(Func<Task<bool>> settled, CancellationToken ct) =>
        TickUntilAsync(Runtime, TestNamespace, settled, ct);

    /// <summary>
    /// Enqueues <paramref name="input"/> as <paramref name="jobName"/> in the test namespace, drives one
    /// runtime tick to completion, and returns the enqueue outcome (internal id and public ref).
    /// </summary>
    protected async Task<EnqueueJobResponse> EnqueueAndRunAsync(string jobName, object input, CancellationToken ct)
    {
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();
        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(input);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, jobName, payload, null, null, null), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        return enqueued;
    }
}

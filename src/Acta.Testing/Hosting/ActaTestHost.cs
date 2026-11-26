using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Acta.Testing;

/// <summary>
/// Stands up an Acta runtime against an integrator's provider on a throwaway schema, for testing their
/// jobs with any test framework. The integrator wires the provider + their manifest in the callback;
/// the host migrates (when the provider's <c>MigrateOnStartup</c> is set) or preflights the
/// existing migration history (when it is not), deploys the jobs as a development start does, and exposes <see cref="IJobs"/>
/// + a deterministic <c>RunOnce</c> drive.
/// </summary>
public static class ActaTestHost
{
    /// <summary>
    /// Build and initialize a test host. <paramref name="configureJobs"/> receives the
    /// <see cref="IActaBuilder"/> and the schema to offer the provider; the integrator calls e.g.
    /// <c>j.UsePostgres(opts =&gt; { opts.ConnectionString = …; opts.Schema = schema; opts.MigrateOnStartup = true; }).Run&lt;TManifest&gt;(ns)</c>
    /// (or <c>j.Run(ns, w =&gt; w.AddManifest&lt;TManifest&gt;())</c> for several manifests).
    /// <para>
    /// Set the provider's <c>MigrateOnStartup</c> whenever the host owns its schema: nothing has
    /// provisioned a throwaway schema, so without it the bootstrap's migration-history preflight throws
    /// instead of migrating.
    /// </para>
    /// <para>A start that fails disposes the services it built before it throws: there is no host to dispose after it.</para>
    /// </summary>
    public static async Task<IActaTestHost> StartAsync(
        Action<IActaBuilder, string> configureJobs,
        ActaTestHostOptions? options = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configureJobs);
        options ??= new ActaTestHostOptions();
        var schema = options.Schema ?? "acta_test_" + Guid.NewGuid().ToString("N")[..12];

        var services = new ServiceCollection();
        services.UseActa(j => configureJobs(j, schema));
        options.ConfigureServices?.Invoke(services);
        // A handler's service may take an ILogger<T>, which a host without logging cannot build; a test that wants the
        // lines registers logging in ConfigureServices, and these only fill in when it did not.
        services.TryAddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.TryAdd(ServiceDescriptor.Singleton(typeof(ILogger<>), typeof(NullLogger<>)));
        // No generic host runs here to supply the application lifetime a handler's service may take.
        services.TryAddSingleton<IHostApplicationLifetime>(new NeverStoppingLifetime());
        var provider = services.BuildServiceProvider(validateScopes: true);
        try
        {
            // The options checks a generic host runs before its services start, so a host with no worker refuses what a
            // worker host refuses.
            provider.GetService<IStartupValidator>()?.Validate();

            var runtimes = provider.GetServices<WorkerRuntime>().ToArray();
            // A test host deploys its jobs as a development start does, whatever MigrateOnStartup says: a schema another
            // step provisioned still has none of this host's definitions, and a test has no deploy step of its own. A
            // namespace a deploy verb has recorded is left alone here too, and admits only the versions deployed there.
            await WorkerRuntimeStartup.RunAsync(
                provider.GetServices<IProviderBootstrap>(),
                provider.GetRequiredService<CatalogDeployer>(),
                provider.GetRequiredService<LedgerOperations>(),
                provider.GetRequiredService<LedgerRegistry>(),
                runtimes,
                ct
            );

            // Lets the run-once helper stop retrying an empty claim as soon as the row can no longer be
            // claimed, instead of waiting out its budget to say so.
            foreach (var runtime in runtimes)
            {
                runtime.AttachClaimabilityProbe(provider);
            }

            // The schema the session resolved, so a callback that left the provider's default in place is named as it is.
            return new HostImpl(provider, runtimes, provider.GetRequiredService<IDbSession>().Schema);
        }
        catch
        {
            // No host reaches the caller, so nothing else disposes what the provider built.
            await provider.DisposeAsync();
            throw;
        }
    }

    private sealed class HostImpl(ServiceProvider provider, WorkerRuntime[] runtimes, string schema) : IActaTestHost
    {
        public string Schema => schema;

        public IServiceProvider Services => provider;

        public IJobs Jobs => provider.GetRequiredService<IJobs>();

        public IActaOperations Operations => provider.GetRequiredService<IActaOperations>();

        private IDbSession Db => provider.GetRequiredService<IDbSession>();

        public async Task<ActaRunStatus> RunOnceAsync(string jobNamespace, CancellationToken ct = default)
        {
            var runtime = ResolveRuntime(jobNamespace);
            var outcome = await runtime.RunOnceAsync(jobNamespace, ct);
            return (ActaRunStatus)(byte)outcome;
        }

        public async Task<ActaRunStatus> RunOnceAsync(JobLookup job, CancellationToken ct = default)
        {
            if (runtimes.Length == 0)
            {
                throw new InvalidOperationException(
                    "RunOnceAsync requires a worker. Call Run<TManifest>(namespace) in the start callback."
                );
            }

            // Multi-worker hosts route by the job's own namespace, so Scenario drive helpers work
            // regardless of how many Run(...) namespaces the host registered.
            WorkerRuntime runtime;
            long jobId;
            if (runtimes.Length == 1)
            {
                runtime = runtimes[0];
                jobId = await JobIdAsync(job, ct);
            }
            else
            {
                var row = await Jobs.GetAsync(job, ct) ?? throw NoSuchJob(job);
                runtime = ResolveRuntime(row.JobNamespace);
                jobId = row.JobId;
            }

            var outcome = await runtime.RunOnceAsync(jobId, ct);
            return (ActaRunStatus)(byte)outcome;
        }

        public async Task<ActaRecoveryReport> RunRecoveryOnceAsync(string jobNamespace, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(jobNamespace);
            var runtime = ResolveRuntime(jobNamespace);
            if (!runtime.RegisteredNamespaceIds.TryGetValue(jobNamespace, out var namespaceId))
            {
                throw new InvalidOperationException($"Namespace '{jobNamespace}' has no id yet. Call InitializeAsync before recovery.");
            }

            var outcome = await provider
                .GetRequiredService<RecoveryPass>()
                .RunAsync(namespaceId, jobNamespace, releasedWorkerIds: null, ct);
            return new ActaRecoveryReport(outcome.DeadWorkersMarked, outcome.ReclaimedJobs, outcome.ReleasedChildLatches);
        }

        public async Task ForceJobDueAsync(JobLookup job, CancellationToken ct = default) =>
            await MakeDueAsync(await JobIdAsync(job, ct), ct);

        private async Task MakeDueAsync(long jobId, CancellationToken ct)
        {
            var affected = await Db.From<JobStateEntity>()
                .Where(r => r.Id == jobId)
                .UpdateOnlyAsync(
                    () => new JobStateEntity { NextRunAtUtc = DateTime.UtcNow.AddMinutes(-1), ModifiedAtUtc = DbFn.UtcNow },
                    ct
                );
            if (affected != 1)
            {
                throw new InvalidOperationException($"ForceJobDueAsync expected one jobs_state row for job {jobId}, found {affected}.");
            }
        }

        public async Task ForceTimerDueAsync(JobLookup job, string? name = null, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var timer = await FindPendingTimerAsync(jobId, name, ct);
            var due = DateTime.UtcNow.AddMinutes(-1);
            var affected = await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Timer && c.CheckpointName == timer.CheckpointName)
                .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = due, ModifiedAtUtc = DbFn.UtcNow }, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceTimerDueAsync expected one timer row for job {jobId} name '{timer.CheckpointName}', found {affected}."
                );
            }

            await MakeDueAsync(jobId, ct);
        }

        public async Task ForceWaitTimeoutDueAsync(JobLookup job, string? name = null, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var wait = await FindPendingWaitAsync(jobId, name, ct);
            var due = DateTime.UtcNow.AddMinutes(-1);
            var affected = await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == wait.Kind && c.CheckpointName == wait.CheckpointName)
                .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = due, ModifiedAtUtc = DbFn.UtcNow }, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceWaitTimeoutDueAsync expected one wait row for job {jobId} name '{wait.CheckpointName}', found {affected}."
                );
            }

            // The deadline lives on the checkpoint, but claimability lives on the jobs_state row: both must move
            // or the job stays parked past its own expiration.
            await MakeDueAsync(jobId, ct);
        }

        public async Task ForceGroupWaitTimeoutDueAsync(JobLookup job, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var moved = await WaitTimeoutStaging.ForceGroupWaitDueAsync(Db, jobId, DateTime.UtcNow.AddMinutes(-1), ct);
            if (moved == 0)
            {
                throw new InvalidOperationException(
                    $"Job {jobId} stores no group wait deadline to force due; an unbounded group wait never times out."
                );
            }

            await MakeDueAsync(jobId, ct);
        }

        public async Task ExpireExecutionLeaseAsync(JobLookup job, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var affected = await Db.From<JobStateEntity>()
                .Where(r => r.Id == jobId && r.LeasedByWorkerId != null)
                .UpdateOnlyAsync(
                    () => new JobStateEntity { LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5), ModifiedAtUtc = DbFn.UtcNow },
                    ct
                );
            if (affected != 1)
            {
                throw new InvalidOperationException($"Job {jobId} does not currently have an execution lease to expire.");
            }
        }

        public async Task ForceScheduleDueAsync(ScheduleLookup schedule, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(schedule);
            var path = $"{schedule.JobNamespace}/{schedule.JobName}/{schedule.ScheduleName}";
            var target = await provider.GetRequiredService<SchedulesOperations>().GetScheduleTargetAsync(schedule, ct)
                ?? throw new InvalidOperationException($"Schedule '{path}' does not exist; register it before forcing it due.");
            if (target.Timing.ExpressionKind == ScheduleExpressionKindCode.Calendar || target.Timing.AvailabilityCalendarName is not null)
            {
                // The admitter skips a cursor the calendar does not produce, so an arbitrary instant can never be due.
                throw new InvalidOperationException(
                    $"Schedule '{path}' is bound to a calendar, which admits only the instants the calendar produces; advance the host's clock to one of them, or fire the permanent job with TriggerAsync."
                );
            }

            // Moments ago on the admitter's clock rather than a minute: the admitter decides a late occurrence by the
            // misfire policy, and the default grace is sixty seconds, so a forced occurrence stays on time.
            var due = target.NowUtc.AddSeconds(-5);
            var affected = await Db.From<ScheduleStateEntity>()
                .Where(r => r.Id == target.ScheduleId)
                .UpdateOnlyAsync(
                    () =>
                        new ScheduleStateEntity
                        {
                            NextOccurrenceAtUtc = due,
                            NextEvaluationAtUtc = due,
                            ModifiedAtUtc = DbFn.UtcNow,
                        },
                    ct
                );
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceScheduleDueAsync expected one schedules_state row for schedule {target.ScheduleId}, found {affected}."
                );
            }
        }

        public async Task<ActaAdmissionReport> AdmitOnceAsync(string jobNamespace, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(jobNamespace);
            var pass = await ResolveRuntime(jobNamespace).AdmitOnceAsync(jobNamespace, ct);
            return new ActaAdmissionReport(pass.Admitted);
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();

        private WorkerRuntime ResolveRuntime(string jobNamespace)
        {
            return runtimes.Length == 0
                    ? throw new InvalidOperationException(
                        "RunOnceAsync requires a worker. Call Run<TManifest>(namespace) in the start callback."
                    )
                : runtimes.Length == 1 ? runtimes[0]
                : runtimes.Single(r => r.RegisteredNamespaceIds.ContainsKey(jobNamespace));
        }

        private async Task<long> JobIdAsync(JobLookup job, CancellationToken ct) =>
            (await Jobs.GetIdAsync(job, ct))?.JobId ?? throw NoSuchJob(job);

        private static InvalidOperationException NoSuchJob(JobLookup job)
        {
            var named = job.Kind switch
            {
                JobLookupKind.JobRef => $"Job {job.JobRef}",
                JobLookupKind.IdempotencyKey => $"No job with idempotency key '{job.IdempotencyKey}' in '{job.JobNamespace}'",
                _ => $"Job {job.JobId}",
            };
            return new InvalidOperationException($"{named} does not exist; enqueue it before driving it.");
        }

        private async Task<CheckpointEntity> FindPendingTimerAsync(long jobId, string? name, CancellationToken ct)
        {
            var checkpoints = await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Timer && c.Status == CheckpointStatusCode.Pending)
                .ToListAsync(ct);
            var candidates = checkpoints.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(name))
            {
                candidates = candidates.Where(c => c.CheckpointName == name);
            }

            var checkpoint = candidates.OrderBy(c => c.DueAtUtc ?? DateTime.MaxValue).FirstOrDefault();
            if (checkpoint is null)
            {
                var target = string.IsNullOrWhiteSpace(name) ? "a pending Timer checkpoint" : $"Timer checkpoint '{name}'";
                throw new InvalidOperationException($"Job {jobId} has no {target} to force due.");
            }

            return checkpoint;
        }

        private async Task<CheckpointEntity> FindPendingWaitAsync(long jobId, string? name, CancellationToken ct)
        {
            var waits = await Db.From<CheckpointEntity>()
                .Where(c =>
                    c.JobId == jobId
                    && (c.Kind == CheckpointKindCode.Signal || c.Kind == CheckpointKindCode.Child)
                    && c.Status == CheckpointStatusCode.Pending
                )
                .ToListAsync(ct);
            var candidates = waits.Where(c => c.DueAtUtc is not null);
            if (!string.IsNullOrWhiteSpace(name))
            {
                candidates = candidates.Where(c => c.CheckpointName == name);
            }

            var wait = candidates.OrderBy(c => c.DueAtUtc).FirstOrDefault();
            return wait
                ?? throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(name)
                        ? $"Job {jobId} has no pending wait with an expiration to force due; an unbounded wait never times out."
                        : $"Job {jobId} has no pending wait '{name}' with an expiration to force due; an unbounded wait never times out."
                );
        }
    }
}

/// <summary>
/// Optional configuration for <see cref="ActaTestHost.StartAsync"/>.
/// </summary>
public sealed class ActaTestHostOptions
{
    /// <summary>
    /// The schema offered to the <c>configureJobs</c> callback for the provider call to bind, on SQLite the prefix of
    /// Acta's names. Defaults to a unique throwaway name (<c>acta_test_{n}</c>).
    /// </summary>
    public string? Schema { get; set; }

    /// <summary>Extra DI registrations (fakes and the handlers' own dependencies) applied after <c>UseActa</c>.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }
}

/// <summary>
/// The application lifetime a test host supplies when the test registers none: its tokens never fire and a stop request
/// does nothing, since the test ends the run by disposing the host.
/// </summary>
internal sealed class NeverStoppingLifetime : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => CancellationToken.None;

    public CancellationToken ApplicationStopped => CancellationToken.None;

    public void StopApplication() { }
}

/// <summary>
/// Test-only drive helpers that claim a <em>specific</em> job by id and retry while the claim comes
/// back empty. The single-row claim uses READPAST, so under parallel load a sibling's concurrent
/// activity on the shared ready index can momentarily hide a freshly-committed row; production
/// tolerates this by ticking again (its batch loop never depends on one tick), so these reproduce that
/// for the deterministic single-shot test primitives. Retry up to a short budget, then return the last
/// result so a genuinely unclaimable job still surfaces <see cref="RunOnceStatus.NothingClaimed"/> /
/// an empty claim. The retry lives here (test code), never in the production claim path.
/// </summary>
/// <remarks>
/// An empty claim is transient only while the row is still claimable: a Ready row may yet be taken,
/// whether the empty answer was a skip or the row is not due; a Suspended row with a due instant is a
/// bounded wait the claim admits once that instant passes, and a scenario that ticks a parent toward a
/// child-wait deadline depends on that; a Suspended row with no due instant is an unbounded wait nothing
/// here can release, and every other status is owned, paused or finished. For those the answer will not
/// change however long this waits, and a fact expecting it used to wait out the whole budget to hear it,
/// which over the suite was more waiting than testing. A host attaches its services per runtime and the
/// loop then stops as soon as the row is no longer claimable; a host that attaches nothing keeps the
/// budget. The claim-only helper keys on a store, not a runtime, and keeps the budget: it obtains a lease
/// that is expected to succeed, so it only ever pays on failure.
/// </remarks>
internal static class TestRunners
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    // The answer changes only when the claim itself succeeds, which the loop already sees, so the
    // status is read at most this often rather than on every empty claim.
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMilliseconds(500);

    private static readonly ConditionalWeakTable<WorkerRuntime, Func<long, CancellationToken, ValueTask<bool>>> s_probes = new();

    /// <summary>
    /// Lets the run-once loop stop retrying an empty claim once the row can no longer be claimed. The probe reads the
    /// concrete database clock, which no test's clock fault wraps, so the probe never takes a fault meant for the engine.
    /// </summary>
    internal static void AttachClaimabilityProbe(this WorkerRuntime runtime, IServiceProvider services)
    {
        var jobs = services.GetRequiredService<IJobs>();
        var clock = services.GetRequiredService<ClockOperations>();
        s_probes.AddOrUpdate(runtime, (jobId, ct) => StillClaimableAsync(jobs, clock, jobId, ct));
    }

    /// <summary>
    /// Convenience overload taking the enqueue result directly: <c>Runtime.RunOnceAsync(enqueued, ct)</c>.
    /// </summary>
    internal static Task<RunOnceStatus> RunOnceAsync(this WorkerRuntime runtime, EnqueueJobResponse enqueued, CancellationToken ct) =>
        runtime.RunOnceAsync(enqueued.JobId, ct);

    /// <summary>
    /// Claim and run the specific job <paramref name="jobId"/> in this runtime's (single) namespace,
    /// retrying the by-id claim while it is transiently skipped. The deterministic "run my job" drive.
    /// Retries only NothingClaimed: any settled outcome ends the loop, including Rearmed from an
    /// concurrency-key bounce, so a test that expects completion past a held key must tick again itself.
    /// </summary>
    internal static async Task<RunOnceStatus> RunOnceAsync(this WorkerRuntime runtime, long jobId, CancellationToken ct)
    {
        var jobNamespace = runtime.RegisteredNamespaceIds.Keys.Single();
        s_probes.TryGetValue(runtime, out var stillClaimable);
        // The budget covers the retries, not the first drive: a drive that repeats a failing start or
        // completion paces its own retry and can outlast the budget on a loaded box, and the row it leaves
        // Ready still deserves the re-claim this loop exists for.
        Stopwatch? elapsed = null;
        var lastProbe = -ProbeEvery;
        while (true)
        {
            var outcome = await runtime.RunOnceAsync(jobNamespace, jobId, ct);
            elapsed ??= Stopwatch.StartNew();
            if (outcome != RunOnceStatus.NothingClaimed || elapsed.Elapsed > Budget)
            {
                return outcome;
            }

            if (stillClaimable is not null && elapsed.Elapsed - lastProbe >= ProbeEvery)
            {
                lastProbe = elapsed.Elapsed;
                if (!await stillClaimable(jobId, ct))
                {
                    return outcome;
                }
            }

            await Task.Delay(25, ct);
        }
    }

    // Claimable now, not some day: a sleeping, backing-off or bounded-waiting job is due only at its next run, so a drive
    // of it answers NothingClaimed at once instead of waiting out the budget. The due instant is read against the database
    // clock the claim compares it with, not this host's clock or a test's IActaClock. A second of slack keeps a drive
    // retrying a row due within it, such as a one-second wait timeout.
    private static async ValueTask<bool> StillClaimableAsync(IJobs jobs, ClockOperations clock, long jobId, CancellationToken ct) =>
        await jobs.GetAsync(JobLookup.ById(jobId), ct) is { } job
        && (job.Status == JobStatusCode.Ready || (job.Status == JobStatusCode.Suspended && job.NextRunAtUtc is not null))
        && (job.NextRunAtUtc is not { } due || due <= (await clock.GetUtcNowAsync(ct)).AddSeconds(1));

    /// <summary>
    /// Convenience overload taking the enqueue result directly.
    /// </summary>
    internal static Task<IReadOnlyList<ClaimedJob>> ClaimJobAsync(
        this ExecutionOperations execution,
        int namespaceId,
        int workerId,
        int leaseTtlSeconds,
        EnqueueJobResponse enqueued,
        CancellationToken ct
    ) => execution.ClaimJobAsync(namespaceId, workerId, leaseTtlSeconds, enqueued.JobId, ct);

    /// <summary>
    /// Claim the specific job <paramref name="jobId"/> without running it, retrying while the claim is
    /// transiently skipped. For setups that need a claimed-but-not-run lease (heartbeat / reclaim).
    /// </summary>
    internal static async Task<IReadOnlyList<ClaimedJob>> ClaimJobAsync(
        this ExecutionOperations execution,
        int namespaceId,
        int workerId,
        int leaseTtlSeconds,
        long jobId,
        CancellationToken ct
    )
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var claim = (
                await execution.ClaimJobAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 1), leaseTtlSeconds, jobId, ct)
            ).Jobs;
            if (claim.Count > 0 || elapsed.Elapsed > Budget)
            {
                return claim;
            }
            await Task.Delay(25, ct);
        }
    }
}

/// <summary>
/// The one implementation of "move a bounded group wait past its deadline", shared by
/// <see cref="IActaTestHost.ForceGroupWaitTimeoutDueAsync"/> and by the conformance specs that drive a
/// WorkerRuntime directly instead of a test host. Two copies of it could disagree about which rows a
/// staged expiry moves, and the failure mode is a test that reads as passing.
/// </summary>
internal static class WaitTimeoutStaging
{
    /// <summary>
    /// Rewrites every stored group deadline on <paramref name="jobId"/> to <paramref name="dueAtUtc"/>
    /// and moves every armed child latch to the same instant, which is what real elapsed time would do
    /// to both. Rewinding the latches alone would leave the deadline in the future and let a member
    /// armed after it start a fresh countdown. Returns how many group deadlines were moved, so the
    /// caller can decide whether finding none is an error. <paramref name="deadlineName"/> narrows the
    /// write to one group on a job holding several, which the public helper deliberately does not
    /// expose: an author has no way to know a deadline's derived name.
    /// </summary>
    public static async Task<int> ForceGroupWaitDueAsync(
        IDbSession db,
        long jobId,
        DateTime dueAtUtc,
        CancellationToken ct,
        string? deadlineName = null
    )
    {
        var deadlines = await FindGroupDeadlinesAsync(db, jobId, deadlineName, ct);
        if (deadlines.Count == 0)
        {
            return 0;
        }

        // The bytes are written directly rather than through the payload serializer registry, because
        // this helper holds a db session and nothing else, and JSON for a long is its invariant decimal
        // digits either way. What the shortcut cannot see is a change of payload format on the sink, so
        // the format id is checked rather than assumed: a mismatch means the sink moved and this write
        // would quietly store bytes the runtime cannot read back.
        var value = Encoding.UTF8.GetBytes(dueAtUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        foreach (var name in deadlines)
        {
            await db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Variable && c.CheckpointName == name)
                .UpdateOnlyAsync(() => new CheckpointEntity { Value = value, ModifiedAtUtc = DbFn.UtcNow }, ct);
        }

        await db.From<CheckpointEntity>()
            .Where(c =>
                c.JobId == jobId && c.Kind == CheckpointKindCode.Child && c.Status == CheckpointStatusCode.Pending && c.DueAtUtc != null
            )
            .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = dueAtUtc, ModifiedAtUtc = DbFn.UtcNow }, ct);

        return deadlines.Count;
    }

    /// <summary>
    /// Filtered in memory rather than in the query: the deadline's name is a prefix match on a framework-owned
    /// key, and a job carries a handful of variables at most.
    /// </summary>
    private static async Task<IReadOnlyList<string>> FindGroupDeadlinesAsync(
        IDbSession db,
        long jobId,
        string? deadlineName,
        CancellationToken ct
    )
    {
        var variables = await db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Variable)
            .ToListAsync(ct);
        var deadlines = variables
            .Where(c => c.CheckpointName.StartsWith(JobContext.GroupDeadlinePrefix, StringComparison.Ordinal))
            .Where(c => deadlineName is null || c.CheckpointName == deadlineName)
            .ToList();

        foreach (var deadline in deadlines)
        {
            if (deadline.ValueFormatId != JobPayloadFormat.Json.Id)
            {
                throw new InvalidOperationException(
                    $"Group deadline '{deadline.CheckpointName}' on job {jobId} carries payload format {deadline.ValueFormatId}, not JSON. "
                        + "The staging helper writes the deadline as JSON ticks and has to move with the sink that stores it."
                );
            }
        }

        return [.. deadlines.Select(c => c.CheckpointName)];
    }
}

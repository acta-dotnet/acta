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
    /// <c>j.UsePostgres(opts =&gt; { opts.ConnectionString = "..."; opts.Schema = schema; opts.MigrateOnStartup = true; }).AddWorker&lt;TManifest&gt;()</c>.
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
        services.AddActa(j => configureJobs(j, schema));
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

        private IDbSession Db => provider.GetRequiredService<IDbSession>();

        /// <summary>The database's clock, which claims, waits and recovery compare with; a test cannot replace it.</summary>
        private ClockOperations Clock => provider.GetRequiredService<ClockOperations>();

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
                throw new InvalidOperationException("RunOnceAsync requires a worker. Call AddWorker<TManifest>() in the start callback.");
            }

            // Multi-worker hosts route by the job's own namespace, so Scenario drive helpers work
            // regardless of how many workers the host registered.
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

        public async Task<int> DrainAsync(int maxTicks = 100, CancellationToken ct = default)
        {
            EnsureHasWorkers(nameof(DrainAsync));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTicks);

            var ticks = 0;
            while (ticks < maxTicks)
            {
                var madeProgress = false;
                foreach (var runtime in runtimes)
                {
                    foreach (var ns in runtime.RegisteredNamespaceIds.Keys)
                    {
                        if (await runtime.RunOnceAsync(ns, ct) != RunOnceStatus.NothingClaimed)
                        {
                            ticks++;
                            madeProgress = true;
                            if (ticks >= maxTicks)
                            {
                                break;
                            }
                        }
                    }

                    if (ticks >= maxTicks)
                    {
                        break;
                    }
                }

                if (!madeProgress)
                {
                    return ticks;
                }
            }

            if (await HasDueReadyWorkAsync(ct))
            {
                throw new InvalidOperationException(
                    $"DrainAsync reached maxTicks ({maxTicks}) with work still claimable. Increase maxTicks or check for re-arming loops."
                );
            }

            return ticks;
        }

        public async Task<GetJobResponse> RunToCompletionAsync(JobLookup job, int maxTicks = 100, CancellationToken ct = default)
        {
            EnsureHasWorkers(nameof(RunToCompletionAsync));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTicks);

            var jobId = await JobIdAsync(job, ct);
            var lookup = JobLookup.ById(jobId);
            for (var ticks = 0; ticks < maxTicks; ticks++)
            {
                var current = await Jobs.GetAsync(lookup, ct) ?? throw NoSuchJob(job);
                if (current.Status.IsFinished)
                {
                    return current;
                }

                var madeProgress = false;
                if (current.Status == JobStatus.Ready || (current.Status == JobStatus.Suspended && current.NextRunAtUtc is not null))
                {
                    var targetRuntime = ResolveRuntime(current.JobNamespace);
                    madeProgress = await targetRuntime.RunOnceAsync(current.JobNamespace, jobId, ct) != RunOnceStatus.NothingClaimed;
                }

                if (!madeProgress)
                {
                    foreach (var runtime in runtimes)
                    {
                        foreach (var ns in runtime.RegisteredNamespaceIds.Keys)
                        {
                            if (await runtime.RunOnceAsync(ns, ct) != RunOnceStatus.NothingClaimed)
                            {
                                madeProgress = true;
                                break;
                            }
                        }

                        if (madeProgress)
                        {
                            break;
                        }
                    }
                }

                if (!madeProgress)
                {
                    var after = await Jobs.GetAsync(lookup, ct) ?? throw NoSuchJob(job);
                    return after.Status.IsFinished
                        ? after
                        : throw new InvalidOperationException(
                            $"Job {after.JobRef} ('{after.JobName}') is {after.Status} and no work is claimable."
                        );
                }
            }

            var final = await Jobs.GetAsync(lookup, ct) ?? throw NoSuchJob(job);
            return final.Status.IsFinished
                ? final
                : throw new InvalidOperationException($"Job {final.JobRef} ('{final.JobName}') did not finish within {maxTicks} ticks.");
        }

        private void EnsureHasWorkers(string method)
        {
            if (runtimes.Length == 0)
            {
                throw new InvalidOperationException($"{method} requires a worker. Call AddWorker<TManifest>() in the start callback.");
            }
        }

        private async Task<bool> HasDueReadyWorkAsync(CancellationToken ct)
        {
            var namespaceIds = runtimes.SelectMany(r => r.RegisteredNamespaceIds.Values).Distinct().ToArray();
            if (namespaceIds.Length == 0)
            {
                return false;
            }

            var now = await Clock.GetUtcNowAsync(ct);
            foreach (var namespaceId in namespaceIds)
            {
                if (await TestStagingSql.CountDueReadyJobsAsync(Db, namespaceId, now, ct) > 0)
                {
                    return true;
                }
            }

            return false;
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

        public async Task ForceDueAsync(JobLookup job, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var current = await Jobs.GetAsync(JobLookup.ById(jobId), ct) ?? throw NoSuchJob(job);
            var pastUtc = await PastUtcAsync(ct);

            var waits = await TestStagingSql.ListPendingWaitsAsync(Db, jobId, ct);
            var boundedWait = waits
                .Where(c => c.DueAtUtc is not null)
                .OrderBy(c => c.DueAtUtc)
                .Cast<TestStagingSql.PendingCheckpoint?>()
                .FirstOrDefault();
            if (boundedWait is { } wait)
            {
                if (wait.Kind == CheckpointKind.Child && await WaitTimeoutStaging.ForceGroupWaitDueAsync(Db, jobId, pastUtc, ct) > 0)
                {
                    await MakeDueAsync(jobId, pastUtc, ct);
                    return;
                }

                var affected = await TestStagingSql.SetCheckpointDueAsync(Db, jobId, wait.Kind, wait.CheckpointName, pastUtc, ct);
                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        $"ForceDueAsync expected one wait row for job {jobId} name '{wait.CheckpointName}', found {affected}."
                    );
                }

                await MakeDueAsync(jobId, pastUtc, ct);
                return;
            }

            var timers = await TestStagingSql.ListPendingTimersAsync(Db, jobId, ct);
            var pendingTimer = timers
                .OrderBy(c => c.DueAtUtc ?? DateTime.MaxValue)
                .Cast<TestStagingSql.PendingCheckpoint?>()
                .FirstOrDefault();
            if (pendingTimer is { } timer)
            {
                var affected = await TestStagingSql.SetCheckpointDueAsync(
                    Db,
                    jobId,
                    CheckpointKind.Timer,
                    timer.CheckpointName,
                    pastUtc,
                    ct
                );
                if (affected != 1)
                {
                    throw new InvalidOperationException(
                        $"ForceDueAsync expected one timer row for job {jobId} name '{timer.CheckpointName}', found {affected}."
                    );
                }

                await MakeDueAsync(jobId, pastUtc, ct);
                return;
            }

            if (waits.Count > 0 || current.Status == JobStatus.Suspended)
            {
                throw new InvalidOperationException(
                    $"Job {jobId} has no pending wait with an expiration to force due; an unbounded wait never times out."
                );
            }

            await MakeDueAsync(jobId, pastUtc, ct);
        }

        public async Task ForceJobDueAsync(JobLookup job, CancellationToken ct = default) =>
            await MakeDueAsync(await JobIdAsync(job, ct), await PastUtcAsync(ct), ct);

        /// <summary>
        /// A helper that moves a checkpoint and its job reads this once and writes the one instant to both, as a suspend
        /// does: recovery and resume know the signal or child wait a job is parked on by the two being equal.
        /// </summary>
        private async Task<DateTime> PastUtcAsync(CancellationToken ct) => (await Clock.GetUtcNowAsync(ct)).AddMinutes(-1);

        private async Task MakeDueAsync(long jobId, DateTime pastUtc, CancellationToken ct)
        {
            var affected = await TestStagingSql.SetJobNextRunAsync(Db, jobId, pastUtc, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException($"ForceJobDueAsync expected one jobs_state row for job {jobId}, found {affected}.");
            }
        }

        public async Task ForceTimerDueAsync(JobLookup job, string? name = null, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var timer = await FindPendingTimerAsync(jobId, name, ct);
            var pastUtc = await PastUtcAsync(ct);
            var affected = await TestStagingSql.SetCheckpointDueAsync(Db, jobId, CheckpointKind.Timer, timer.CheckpointName, pastUtc, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceTimerDueAsync expected one timer row for job {jobId} name '{timer.CheckpointName}', found {affected}."
                );
            }

            await MakeDueAsync(jobId, pastUtc, ct);
        }

        public async Task ForceWaitTimeoutDueAsync(JobLookup job, string? name = null, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var wait = await FindPendingWaitAsync(jobId, name, ct);
            var pastUtc = await PastUtcAsync(ct);
            var affected = await TestStagingSql.SetCheckpointDueAsync(Db, jobId, wait.Kind, wait.CheckpointName, pastUtc, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceWaitTimeoutDueAsync expected one wait row for job {jobId} name '{wait.CheckpointName}', found {affected}."
                );
            }

            // The deadline lives on the checkpoint, but claimability lives on the jobs_state row: both must move
            // or the job stays parked past its own expiration.
            await MakeDueAsync(jobId, pastUtc, ct);
        }

        public async Task ForceGroupWaitTimeoutDueAsync(JobLookup job, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var pastUtc = await PastUtcAsync(ct);
            var moved = await WaitTimeoutStaging.ForceGroupWaitDueAsync(Db, jobId, pastUtc, ct);
            if (moved == 0)
            {
                throw new InvalidOperationException(
                    $"Job {jobId} stores no group wait deadline to force due; an unbounded group wait never times out."
                );
            }

            await MakeDueAsync(jobId, pastUtc, ct);
        }

        public async Task ExpireExecutionLeaseAsync(JobLookup job, CancellationToken ct = default)
        {
            var jobId = await JobIdAsync(job, ct);
            var affected = await TestStagingSql.SetJobLeaseExpiredAsync(Db, jobId, (await Clock.GetUtcNowAsync(ct)).AddMinutes(-5), ct);
            if (affected != 1)
            {
                throw new InvalidOperationException($"Job {jobId} does not currently have an execution lease to expire.");
            }
        }

        public async Task SetVariableAsync<T>(JobLookup job, string name, T value, CancellationToken ct = default)
        {
            // The rule a raised signal's name follows, which is the handler's own: a name under sys. is Acta's.
            name = NameSyntax.CanonicalizeDataName(name, nameof(name), reserveSystem: true);
            // Serialized as the handler reads it, UseJsonPayloads included; a payload is stored as it is, as a handler's is.
            var payload =
                value is null ? JobPayload.None
                : value is JobPayload exact ? exact
                : provider.GetRequiredService<IJobPayloadSerializerRegistry>().Resolve(JobPayloadFormat.Json.Id).Serialize(value);
            var maxBytes = provider.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;
            if (payload.Data.Length > maxBytes)
            {
                throw new PayloadTooLargeException($"variable '{name}'", payload.Data.Length, maxBytes);
            }

            var jobId = await JobIdAsync(job, ct);
            // A value whose JSON is null removes the variable, as a handler's does.
            if (!await TestStagingSql.SetVariableAsync(Db, jobId, name, payload.IsJsonNull ? JobPayload.None : payload, ct))
            {
                throw new InvalidOperationException(
                    $"Job {jobId} is executing, and its variables are the running handler's to write; set '{name}' before the attempt starts or after it ends."
                );
            }
        }

        public async Task ForceJobAgeAsync(JobLookup job, TimeSpan age, CancellationToken ct = default)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
            var jobId = await JobIdAsync(job, ct);
            var affected = await TestStagingSql.SetJobCreatedAsync(Db, jobId, await Clock.GetUtcNowAsync(ct) - age, ct);
            if (affected != 1)
            {
                throw new InvalidOperationException($"ForceJobAgeAsync expected one jobs row for job {jobId}, found {affected}.");
            }
        }

        public async Task ForceScheduleDueAsync(ScheduleLookup schedule, CancellationToken ct = default) =>
            await MakeScheduleDueAsync(schedule, ct);

        private async Task<GetScheduleTargetResponse> MakeScheduleDueAsync(ScheduleLookup schedule, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(schedule);
            var path = $"{schedule.JobNamespace}/{schedule.JobName}/{schedule.ScheduleName}";
            var target = await provider.GetRequiredService<SchedulesOperations>().GetScheduleTargetAsync(schedule, ct)
                ?? throw new InvalidOperationException($"Schedule '{path}' does not exist; register it before forcing it due.");
            if (target.Timing.ExpressionKind == ScheduleExpressionKind.Calendar || target.Timing.AvailabilityCalendarName is not null)
            {
                // The admitter skips a cursor the calendar does not produce, so an arbitrary instant can never be due.
                throw new InvalidOperationException(
                    $"Schedule '{path}' is bound to a calendar, which admits only the instants the calendar allows; trigger the schedule immediately with TriggerAsync."
                );
            }

            // Moments ago on the admitter's clock rather than a minute: the admitter decides a late occurrence by the
            // misfire policy, and the default grace is sixty seconds, so a forced occurrence stays on time.
            var affected = await TestStagingSql.SetScheduleDueAsync(Db, target.ScheduleId, target.NowUtc.AddSeconds(-5), ct);
            if (affected != 1)
            {
                throw new InvalidOperationException(
                    $"ForceScheduleDueAsync expected one schedules_state row for schedule {target.ScheduleId}, found {affected}."
                );
            }

            return target;
        }

        public async Task<GetJobResponse> RunScheduleOnceAsync(ScheduleLookup schedule, CancellationToken ct = default)
        {
            EnsureHasWorkers(nameof(RunScheduleOnceAsync));
            var target = await MakeScheduleDueAsync(schedule, ct);
            if (await AdmitAloneAsync(target, ct) is not { } job)
            {
                var left = await Jobs.Schedules.GetAsync(schedule, ct);
                throw new InvalidOperationException(
                    $"Schedule '{schedule.JobNamespace}/{schedule.JobName}/{schedule.ScheduleName}' was made due and admitted no firing: its "
                        + $"status is {left?.Status} and its evaluation {left?.EvaluationStatus}. A paused schedule admits none, nor does one "
                        + "whose job is held or whose last firing has not ended, one of a suspended namespace or tenant, or one with a start or end bound."
                );
            }

            if (await RunOnceAsync(job, ct) is var ran and (ActaRunStatus.NothingClaimed or ActaRunStatus.Bounced))
            {
                throw new InvalidOperationException(
                    $"The firing of schedule '{schedule.JobNamespace}/{schedule.JobName}/{schedule.ScheduleName}' was admitted, and its "
                        + $"handler did not run ({ran}): the host needs a worker of that namespace, and the job a free concurrency slot and rate."
                );
            }

            return await Jobs.GetAsync(job, ct) ?? throw NoSuchJob(job);
        }

        /// <summary>
        /// One admission pass over a single schedule, with the admitter's own plan and statement: every other due schedule,
        /// one of the same permanent job included, stays due. Answers the job the firing runs as, or null when the schedule's
        /// policies admit none.
        /// </summary>
        private async Task<JobLookup?> AdmitAloneAsync(GetScheduleTargetResponse target, CancellationToken ct)
        {
            var schedules = provider.GetRequiredService<SchedulesOperations>();
            var clock = provider.GetRequiredService<IActaClock>();
            // Another host on the schema can move the schedule between the read and the apply, which answers a stale plan.
            for (var replan = 0; replan < 4; replan++)
            {
                var now = await clock.GetUtcNowAsync(ct);
                var due = (await schedules.ListDueSchedulesAsync(target.NamespaceId, now, int.MaxValue, ct)).Schedules;
                var plan = ScheduleAdmitter.Plan(
                    target.NamespaceId,
                    [.. due.Where(s => s.ScheduleId == target.ScheduleId)],
                    now,
                    // A schedule bound to a calendar was refused when it was made due, so the timing is the whole source.
                    static timing => new ScheduleSource(timing, null, null)
                );
                if (plan.Groups is not [var group])
                {
                    return null;
                }

                if ((await schedules.AdmitScheduleFiringsAsync(plan, ct)).Groups[0].Applied)
                {
                    if (!group.Admit)
                    {
                        return null;
                    }

                    return group.JobId is { } permanent ? JobLookup.ById(permanent) : group.JobRef!.Value;
                }
            }

            return null;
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
                        "RunOnceAsync requires a worker. Call AddWorker<TManifest>() in the start callback."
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
                JobLookupKind.Permanent => $"Permanent job {job.JobNamespace}/{job.JobName}",
                _ => $"Job {job.JobId}",
            };
            return new InvalidOperationException($"{named} does not exist; enqueue it before driving it.");
        }

        private async Task<TestStagingSql.PendingCheckpoint> FindPendingTimerAsync(long jobId, string? name, CancellationToken ct)
        {
            var checkpoints = await TestStagingSql.ListPendingTimersAsync(Db, jobId, ct);
            var candidates = checkpoints.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(name))
            {
                candidates = candidates.Where(c => c.CheckpointName == name);
            }

            var checkpoint = candidates
                .OrderBy(c => c.DueAtUtc ?? DateTime.MaxValue)
                .Cast<TestStagingSql.PendingCheckpoint?>()
                .FirstOrDefault();
            if (checkpoint is null)
            {
                var target = string.IsNullOrWhiteSpace(name) ? "a pending Timer checkpoint" : $"Timer checkpoint '{name}'";
                throw new InvalidOperationException($"Job {jobId} has no {target} to force due.");
            }

            return checkpoint.Value;
        }

        private async Task<TestStagingSql.PendingCheckpoint> FindPendingWaitAsync(long jobId, string? name, CancellationToken ct)
        {
            var waits = await TestStagingSql.ListPendingWaitsAsync(Db, jobId, ct);
            var candidates = waits.Where(c => c.DueAtUtc is not null);
            if (!string.IsNullOrWhiteSpace(name))
            {
                candidates = candidates.Where(c => c.CheckpointName == name);
            }

            var wait = candidates.OrderBy(c => c.DueAtUtc).Cast<TestStagingSql.PendingCheckpoint?>().FirstOrDefault();
            return wait is { } found
                ? found
                : throw new InvalidOperationException(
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

    /// <summary>Extra DI registrations (fakes and the handlers' own dependencies) applied after <c>AddActa</c>.</summary>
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

using System.Diagnostics;
using System.Globalization;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

/// <summary>
/// The chaos scenario, the certification: seeds the crash-recovery mix, kills a worker every few seconds for the chaos window while
/// outbox rows stage into a producer database, quiesces, and reconciles every job against its model. The ledger checks
/// follow in <see cref="LedgerValidation"/>.
/// </summary>
public static class ChaosCase
{
    private static readonly string[] KilledShapes = ["charge-", "metered-", "laned-"];

    private static readonly string[] Tenants = ["acme", "globex", "initech"];

    private sealed record CohortJob(string JobName, WorkInput Work, int? DelaySeconds = null, string? Lane = null, bool High = false);

    internal static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        CancellationToken ct
    )
    {
        var tag = $"{environment.Provider}-chaos";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        var source = new SqliteConnectionStringBuilder { DataSource = bundle.Resolve($"repro/state/{tag}/producer.db") }.ToString();
        await using (var producer = new SqliteConnection(source))
        {
            await producer.OpenAsync(ct);
            await using var create = producer.CreateCommand();
            create.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; CREATE TABLE domain_obligations(business_key TEXT PRIMARY KEY);"
                + SqliteMigrations.CreateOutboxScript();
            await create.ExecuteNonQueryAsync(ct);
        }
        using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
        var jobs = host.Services.GetRequiredService<IJobs>();
        foreach (var tenant in Tenants)
        {
            await jobs.Tenants.RegisterAsync(tenant, tenant, ct: ct);
        }
        var executors = scenario.Executors;
        var workers = scenario.Workers[environment.Provider];
        var size = scenario.Jobs[environment.Provider];
        var random = new Random(plan.Seed);
        List<OwnedWorker> owned = [];
        try
        {
            for (var i = 0; i < workers; i++)
            {
                owned.Add(Start());
            }
            await Task.WhenAll(owned.Select(w => w.ReadyAsync(ct)));
            var settings = owned[0].Settings!;
            // A killed worker's lease lapses within one lease, and the recovery pass that reclaims it runs once a lease.
            var warmup = (int)(plan.Policy("faults", "reclaim_lease_terms") * settings.LeaseSeconds);
            var chaos = scenario.Seconds ?? throw new InvalidOperationException("The chaos scenario writes no seconds.");
            if (chaos <= warmup)
            {
                return CaseResult.Incomplete(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    $"The {chaos}s chaos window ends inside the {warmup}s warm-up, so no reclaim could be observed."
                );
            }
            var cohort = Cohort(plan, size, (int)scenario.Setting("step_ms", environment.Provider), warmup, chaos - warmup);
            bundle.Write(
                $"histories/{tag}-model.json",
                new Dictionary<string, string>
                {
                    ["seed"] = plan.Seed.ToString(CultureInfo.InvariantCulture),
                    ["shapes"] = string.Join(", ", cohort.GroupBy(s => s.JobName).Select(g => $"{g.Key} {g.Count()}")),
                    ["warmup_seconds"] = warmup.ToString(CultureInfo.InvariantCulture),
                    ["chaos_seconds"] = chaos.ToString(CultureInfo.InvariantCulture),
                    ["kill"] = "one live worker every kill interval for the chaos window, paused, its in-flight attempts read, then killed",
                },
                VerifyJson.Default.DictionaryStringString
            );
            var acknowledged = 0;
            foreach (var chunk in cohort.Chunk(1000))
            {
                var response = await jobs.EnqueueJobsAsync(
                    chunk
                        .Select(
                            (s, i) =>
                                new EnqueueJobRequest(
                                    "verify",
                                    s.JobName,
                                    JobPayload.Json(s.Work, WorkJson.Default.WorkInput),
                                    IdempotencyKey: s.Work.Key,
                                    Priority: s.High ? JobPriority.High : null,
                                    DelaySeconds: s.DelaySeconds,
                                    // Half the jobs carry one of the tenants, so tenant and untenanted work run side by side.
                                    TenantName: i % (2 * Tenants.Length) < Tenants.Length ? Tenants[i % (2 * Tenants.Length)] : null,
                                    Lane: s.Lane
                                )
                        )
                        .ToArray(),
                    ct
                );
                acknowledged += response.Jobs.Count(j => j.Action == EnqueueJobAction.Inserted);
            }
            Console.WriteLine(
                $"  {tag}: seeded {acknowledged} jobs; {owned.Count} workers, lease {settings.LeaseSeconds}s, warm-up {warmup}s, chaos {chaos}s"
            );
            var outboxRows = (int)
                Math.Clamp(
                    size * plan.Policy("faults", "chaos_mix", "outbox_fraction"),
                    plan.Policy("faults", "chaos_mix", "outbox_rows_min"),
                    plan.Policy("faults", "chaos_mix", "outbox_rows_cap")
                );
            var staging = StageAsync(source, outboxRows, (int)plan.Policy("faults", "chaos_mix", "outbox_chunk_rows"), chaos, ct);
            List<(long Id, long Execution)> victims = [];
            List<List<(long Id, long Execution)>> hits = [];
            var kills = 0;
            var refused = 0;
            var failedStarts = 0;
            var started = Stopwatch.StartNew();
            using (var timer = new PeriodicTimer(TimeSpan.FromSeconds(plan.Policy("faults", "chaos_kill_interval_seconds"))))
            {
                while (started.Elapsed.TotalSeconds < chaos && await timer.WaitForNextTickAsync(ct))
                {
                    var running = owned.Where(w => w.IsRunning).ToArray();
                    var victim = running[random.Next(running.Length)];
                    // Paused, the victim's in-flight attempts are exactly those its kill interrupts.
                    victim.Pause();
                    List<(long Id, long Execution)> inFlight;
                    try
                    {
                        inFlight = await BusyAsync(state, victim.Id, ct);
                    }
                    catch (SqliteException ex) when (ex.SqliteErrorCode == 15)
                    {
                        // SQLITE_PROTOCOL: the read gave up on the WAL index while the victim was paused, so its
                        // in-flight attempts are unknown; it resumes and a later tick kills.
                        victim.Resume();
                        Console.WriteLine(
                            $"  {tag}: {started.Elapsed.TotalSeconds:F0}s | busy probe refused (SQLITE_PROTOCOL), victim resumed"
                        );
                        continue;
                    }
                    if (!victim.Kill())
                    {
                        refused++;
                    }
                    kills++;
                    if (inFlight.Count > 0)
                    {
                        victims.AddRange(inFlight);
                        hits.Add(inFlight);
                    }
                    bundle.Append(
                        "faults.jsonl",
                        new FaultEvidence(
                            $"kill-{kills}",
                            inFlight.Select(v => v.Id.ToString(CultureInfo.InvariantCulture)).ToArray(),
                            inFlight.Count > 0,
                            !victim.IsRunning,
                            false,
                            Provider: environment.Provider,
                            CaseId: scenario.Id,
                            RecordedAtUtc: DateTimeOffset.UtcNow
                        ),
                        VerifyJson.Default.FaultEvidence
                    );
                    // A replacement that exits before readiness is started again, as a process supervisor would; a
                    // start can fail on a saturated host (a login timeout). Every failed start stays in the evidence.
                    for (var attempt = 1; ; attempt++)
                    {
                        var replacement = Start();
                        owned.Add(replacement);
                        try
                        {
                            await replacement.ReadyAsync(ct);
                            break;
                        }
                        catch (InvalidOperationException ex) when (attempt < plan.Policy("faults", "chaos_replacement_start_attempts"))
                        {
                            failedStarts++;
                            Console.WriteLine($"  {tag}: replacement start {attempt} failed, starting again: {ex.Message}");
                        }
                    }
                    var elapsed = started.Elapsed.TotalSeconds;
                    Console.WriteLine(
                        $"  {tag}: {elapsed:F0}s | kill {kills} | busy {hits.Count} | interrupted attempts {victims.Count} | "
                            + (
                                elapsed < warmup
                                    ? $"warm-up, no reclaim possible for {warmup - elapsed:F0}s"
                                    : $"{chaos - elapsed:F0}s of chaos left"
                            )
                    );
                }
            }
            var stagingError = (await staging).Error;
            var producerCounts = await ProducerAsync(source, ct);
            var total = acknowledged + producerCounts.Operations;
            // Work held by killed workers stays Executing until its lease lapses and a recovery pass reclaims it.
            var bound = plan.Deadline(total, settings.LeaseSeconds, environment.DrainRate);
            var quiescing = Stopwatch.StartNew();
            bool quiesced;
            while (true)
            {
                producerCounts = await ProducerAsync(source, ct);
                var (all, done) = await TerminalAsync(state, ct);
                quiesced = producerCounts.Pending == 0 && all == total && done == all;
                if (quiesced || quiescing.Elapsed.TotalSeconds > bound)
                {
                    break;
                }
                if (quiescing.Elapsed.Seconds % 10 == 0)
                {
                    Console.WriteLine(
                        $"  {tag}: quiescing {quiescing.Elapsed.TotalSeconds:F0}s | terminal {done}/{total} | outbox pending {producerCounts.Pending}"
                    );
                }
                await Task.Delay(1000, ct);
            }
            var rows = (await new DurableReader(state).ReadAsync(null, ct)).ToDictionary(r => r.JobId);
            // A charge whose first attempt no kill interrupted has no reason to fail.
            var interruptedCharges = rows
                .Values.Where(r => r.ExecutionNumber > 1 && r.Key.StartsWith("charge-", StringComparison.Ordinal))
                .Select(r => r.Key)
                .ToHashSet(StringComparer.Ordinal);
            var expected = WorkloadModel
                .Expected(cohort.Select(s => s.Work).Concat(producerCounts.Keys.Select(k => new WorkInput(k))))
                .Select(e => interruptedCharges.Contains(e.Key) ? e with { Status = "FailedOrSucceeded" } : e)
                .ToArray();
            var observed = await new DurableReader(state).OutcomesAsync(ct);
            var delivered = observed.Count(o => o.Key.StartsWith("outbox-", StringComparison.Ordinal));
            List<Check> checks = [.. OutcomeCheck.Reconcile(expected, observed)];
            checks.Add(
                new(
                    "outbox-drained",
                    "producer",
                    producerCounts.Pending == 0,
                    $"pending+claimed={producerCounts.Pending} quarantined={producerCounts.Quarantined}"
                )
            );
            checks.Add(
                new(
                    "outbox-delivered",
                    "producer",
                    delivered == producerCounts.Operations,
                    $"staged={producerCounts.Operations} ledger_jobs={delivered}"
                )
            );
            var reclaimed = victims.Count(v => rows.TryGetValue(v.Id, out var row) && row.ExecutionNumber > v.Execution);
            var recoveredHits = hits.Count(hit => hit.Any(v => rows.TryGetValue(v.Id, out var row) && row.ExecutionNumber > v.Execution));
            bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
            var unresolved = observed
                .Where(o => o.Status is not ("Succeeded" or "Failed" or "Cancelled"))
                .Select(o => o.Key)
                .ToHashSet(StringComparer.Ordinal);
            var safe = OutcomeCheck.SafetyFailures(checks.Where(c => c.Code != "outbox-drained"), unresolved, _ => true).Length == 0;
            var live = quiesced && producerCounts.Pending == 0;
            // The kills prove nothing about a shape they never interrupted: the charges, the meters and the lanes each lost attempts.
            var reached = KilledShapes.All(shape =>
                victims.Any(v => rows.TryGetValue(v.Id, out var row) && row.Key.StartsWith(shape, StringComparison.Ordinal))
            );
            var covered = refused == 0 && reached && recoveredHits >= scenario.Setting("busy_kills", environment.Provider);
            // The cohort is what the producer database holds, the rows delivery is checked against: a batch whose commit
            // threw after it was durable counts, one that rolled back does not.
            var staged = producerCounts.Operations;
            var (status, coverage) = Verdict(safe, live, covered, outboxRows, staged);
            var shortCohort =
                staged == outboxRows
                    ? null
                    : $"The outbox producer staged {staged} of {outboxRows} planned operations"
                        + (stagingError is null ? "" : $" ({stagingError})")
                        + ", so delivery of the planned cohort is not proven.";
            List<string> limits = [];
            if (environment.Provider == "sqlite")
            {
                limits.Add(
                    $"SQLite fleet ({workers} workers): SQLite is single-node, so this run does not certify a distributed multi-worker deployment."
                );
            }
            return new(
                scenario.Id,
                environment.Provider,
                "fault",
                0,
                status,
                !safe ? Join("Identity, outcome, or outbox delivery checks failed; exact identities retained.", shortCohort)
                    : !live
                        ? Join(
                            $"The run did not quiesce: {unresolved.Count} jobs unresolved, {producerCounts.Pending} outbox rows undelivered.",
                            shortCohort
                        )
                    : shortCohort is not null ? shortCohort
                    : !covered ? "Required busy-worker kills with observed reclaim, reaching every job shape, were not all established."
                    : limits.Count > 0 ? string.Join(" ", limits)
                    : null,
                safe ? "PASS" : "FAIL",
                live ? "PASS" : "FAIL",
                coverage,
                "NOT_MEASURED",
                new()
                {
                    ["intended_roots"] = new(size, "roots"),
                    ["acknowledged_roots"] = new(acknowledged, "roots"),
                    ["planned_outbox_operations"] = new(outboxRows, "operations"),
                    ["staged_outbox_operations"] = new(staged, "operations"),
                    ["delivered_outbox_jobs"] = new(delivered, "jobs"),
                    ["worker_processes"] = new(workers, "processes"),
                    ["executors_per_worker"] = new(settings.Executors, "executors"),
                    ["worker_heartbeat"] = new(settings.HeartbeatSeconds, "seconds"),
                    ["worker_lease"] = new(settings.LeaseSeconds, "seconds"),
                    ["worker_dead_after"] = new(settings.DeadAfterSeconds, "seconds"),
                    ["warmup_seconds"] = new(warmup, "seconds"),
                    ["chaos_window_seconds"] = new(chaos, "seconds"),
                    ["kills"] = new(kills, "kills"),
                    ["failed_replacement_starts"] = new(failedStarts, "starts"),
                    ["observed_busy_kills"] = new(hits.Count, "kills"),
                    ["kills_with_reclaim"] = new(recoveredHits, "kills"),
                    ["interrupted_attempts"] = new(victims.Count, "attempts"),
                    ["reclaimed_attempts"] = new(reclaimed, "attempts"),
                },
                [
                    $"histories/{tag}-checks.json",
                    $"histories/{tag}-model.json",
                    .. bundle.WriteRows(tag, status == "PASS", expected, observed),
                ]
            );
        }
        finally
        {
            foreach (var process in owned)
            {
                process.Dispose();
            }
        }

        // Chaos certifies the shipped lease timings, not the fault scenarios' compressed heartbeat.
        OwnedWorker Start() => OwnedWorker.Start(state, outboxSource: source, executors: executors, heartbeatSeconds: null);
    }

    /// <summary>
    /// The crash-recovery mix: the protocol's shape fraction each of meters, laned jobs, and charges, the rest slow stepped
    /// jobs. The meters come due together at the warm-up's end and the lanes and charges spread over the rest of the
    /// chaos window, where a kill can interrupt them and its reclaim be observed.
    /// </summary>
    private static CohortJob[] Cohort(RunPlan plan, int jobs, int stepMs, int warmup, int spread)
    {
        double Mix(string name) => plan.Policy("faults", "chaos_mix", name);
        var slice = (int)(jobs * Mix("shape_fraction"));
        var laneDepth = (int)Mix("lane_depth");
        var slowSteps = (int)Mix("slow_steps");
        var metered = Math.Min(Math.Max(3, slice), (int)Mix("metered_roots_cap"));
        var laned = Math.Min(Math.Max(laneDepth, slice), (int)Mix("laned_roots_cap"));
        var lanes = Math.Max(1, laned / laneDepth);
        var charges = Math.Max(1, slice);
        var slow = Math.Max(0, jobs - metered - laned - charges);
        List<CohortJob> cohort =
        [
            .. Enumerable.Range(0, slow).Select(i => new CohortJob("slow-success", new($"slow-{i}", Steps: slowSteps, WorkMs: stepMs))),
        ];
        var meters = plan.Constants.GetProperty("faults").GetProperty("chaos_mix").GetProperty("meter_shares").EnumerateObject().ToArray();
        var remaining = metered;
        for (var m = 0; m < meters.Length; m++)
        {
            var count = m == meters.Length - 1 ? remaining : (int)(metered * meters[m].Value.GetDouble());
            remaining -= count;
            cohort.AddRange(
                Enumerable
                    .Range(0, count)
                    .Select(i => new CohortJob(
                        meters[m].Name,
                        new($"{meters[m].Name}-{i}", WorkMs: (int)Mix("metered_dwell_ms")),
                        warmup,
                        High: true
                    ))
            );
        }
        // A lane's members are enqueued in the order the lane must run them, all due at the lane's instant.
        cohort.AddRange(
            Enumerable
                .Range(0, laned)
                .Select(i => new CohortJob(
                    "laned",
                    new($"laned-{i}", Steps: (int)Mix("lane_steps"), WorkMs: stepMs),
                    warmup + i % lanes % spread,
                    $"lane-{i % lanes}",
                    true
                ))
        );
        cohort.AddRange(
            Enumerable
                .Range(0, charges)
                .Select(i => new CohortJob(
                    "at-most-once-charge",
                    new($"charge-{i}", WorkMs: stepMs * (int)Mix("charge_work_steps"), EffectMode: "charge", AtMostOnce: true),
                    warmup + i % spread,
                    High: true
                ))
        );
        return [.. cohort];
    }

    private static string Join(string reason, string? shortCohort) => shortCohort is null ? reason : $"{reason} {shortCohort}";

    /// <summary>
    /// The case's status and coverage. A safety or liveness failure fails it. It passes only when every required busy
    /// kill was reclaimed and the producer staged its whole planned cohort, since the delivered check can only compare
    /// against what committed; otherwise it is inconclusive.
    /// </summary>
    public static (string Status, string Coverage) Verdict(bool safe, bool live, bool killsCovered, int plannedOutbox, int stagedOutbox)
    {
        var covered = killsCovered && stagedOutbox == plannedOutbox;
        return (
            !safe || !live ? "FAIL"
            : covered ? "PASS"
            : "INCONCLUSIVE",
            covered ? "COMPLETE" : "INCOMPLETE"
        );
    }

    /// <summary>
    /// Stages outbox rows in small committed batches spread over the chaos window, so relay claims race worker kills the
    /// whole time, and answers how many rows committed and, when a batch failed, why.
    /// </summary>
    public static async Task<(int Staged, string? Error)> StageAsync(string source, int total, int chunk, int seconds, CancellationToken ct)
    {
        var pause = TimeSpan.FromSeconds(seconds / (double)(total / chunk + 1));
        var staged = 0;
        try
        {
            for (var first = 0; first < total; first += chunk)
            {
                await using var connection = new SqliteConnection(source);
                await connection.OpenAsync(ct);
                await using var transaction = connection.BeginTransaction(deferred: false);
                for (var i = first; i < Math.Min(total, first + chunk); i++)
                {
                    var work = new WorkInput($"outbox-{i}");
                    await using var domain = connection.CreateCommand();
                    domain.Transaction = transaction;
                    domain.CommandText = "INSERT INTO domain_obligations VALUES(@key)";
                    domain.Parameters.AddWithValue("@key", work.Key);
                    await domain.ExecuteNonQueryAsync(ct);
                    await transaction.AddToActaOutboxAsync(
                        new EnqueueJobRequest(
                            "verify",
                            "work",
                            JobPayload.Json(work, WorkJson.Default.WorkInput),
                            IdempotencyKey: work.Key
                        ),
                        ct: ct
                    );
                }
                await transaction.CommitAsync(ct);
                staged += Math.Min(total, first + chunk) - first;
                await Task.Delay(pause, ct);
            }

            return (staged, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"  chaos outbox staging stopped after {staged} of {total} rows ({ex.GetType().Name}: {ex.Message}).");
            return (staged, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<(long Pending, long Quarantined, int Operations, string[] Keys)> ProducerAsync(
        string source,
        CancellationToken ct
    )
    {
        await using var connection = new SqliteConnection(source);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT SUM(CASE WHEN outbox_status_code <> 90 /* OutboxStatus.Quarantined */ THEN 1 ELSE 0 END), SUM(CASE WHEN outbox_status_code = 90 /* OutboxStatus.Quarantined */ THEN 1 ELSE 0 END) FROM acta_outbox; SELECT business_key FROM domain_obligations ORDER BY business_key;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var pending = reader.IsDBNull(0) ? 0 : reader.GetInt64(0);
        var quarantined = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
        await reader.NextResultAsync(ct);
        List<string> keys = [];
        while (await reader.ReadAsync(ct))
        {
            keys.Add(reader.GetString(0));
        }
        return (pending, quarantined, keys.Count, [.. keys]);
    }

    private static async Task<List<(long Id, long Execution)>> BusyAsync(OwnedProvider state, int pid, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText =
            $"SELECT r.job_id, r.execution_number FROM {state.Table("jobs_state")} r JOIN {state.Table("workers")} w ON w.worker_id=r.leased_by_worker_id JOIN {state.Table("jobs")} j ON j.job_id=r.job_id JOIN {state.Table("definitions")} d ON d.definition_id=j.definition_id WHERE w.process_id={pid} AND r.job_status_code=50 /* JobStatus.Executing */ AND d.definition_name NOT LIKE 'sys.%'";
        List<(long, long)> jobs = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            jobs.Add(
                (
                    Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)
                )
            );
        }
        return jobs;
    }

    /// <summary>How many of the run's jobs exist and how many are terminal; system jobs recur forever and are not the run's.</summary>
    private static async Task<(long All, long Terminal)> TerminalAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // A count over a million rows on a saturated server outlasts the driver's 30 s default.
        command.CommandTimeout = 300;
        command.CommandText =
            $"SELECT COUNT(*), SUM(CASE WHEN r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */) THEN 1 ELSE 0 END) FROM {state.Table("jobs_state")} r JOIN {state.Table("jobs")} j ON j.job_id=r.job_id JOIN {state.Table("definitions")} d ON d.definition_id=j.definition_id WHERE d.definition_name NOT LIKE 'sys.%'";
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            reader.IsDBNull(1) ? 0 : Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)
        );
    }
}

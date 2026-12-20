using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

/// <summary>
/// Orphans more than a thousand running attempts at once: every worker holding them is killed together, and workers that
/// start afterwards recover them as production does, by the recovery pass inside their heartbeat. The ledger then has to
/// show every attempt orphaned once and every job finished as its shape says, the workers' own reports of their reclaim
/// calls no call settling more than its batch (<see cref="ReclaimCalls.Check"/>), and recovery has to be done within
/// the lease, a heartbeat and a command timeout a batch.
/// </summary>
internal static class MassOrphanCase
{
    /// <summary>The count a scenario must exceed: the case exists for a crowd that no single reclaim call may take.</summary>
    public const int MinimumJobs = 1000;

    /// <summary>
    /// The heartbeat these workers run, a second longer than <see cref="OwnedWorker.FaultHeartbeatSeconds"/>: each beat renews
    /// the leases of up to 64 running attempts, and a beat that outlasts the lease would orphan live ones before the kill.
    /// </summary>
    private const int HeartbeatSeconds = 2;

    /// <summary>The logical CPU count where the default starting pool (<c>clamp(cpus * 4, 8, 64)</c>) reaches its 64-executor cap.</summary>
    internal const int FullDefaultPoolCpus = 16;

    /// <summary>The executors a worker starts with and holds for non-returning handlers under the default starting pool.</summary>
    public static int StartingExecutors(int cpus) => Math.Clamp(cpus * 4, 8, 64);

    /// <summary>
    /// Whether <paramref name="workers"/> workers can hold <paramref name="jobs"/> non-returning handlers at once under the
    /// default starting pool <c>clamp(cpus * 4, 8, 64)</c>.
    /// </summary>
    public static bool Fits(int jobs, int workers, int cpus = FullDefaultPoolCpus) =>
        jobs > MinimumJobs && workers > 0 && (long)workers * StartingExecutors(cpus) >= jobs;

    /// <summary>
    /// Seconds a recovery may take once its workers are up: the longest a pass can wait to fall due and be taken (one
    /// lease and a heartbeat), then each batch at most one command timeout, past which the store fails the call.
    /// </summary>
    internal static int RecoveryBound(TimeSpan reclaimWindow, int jobs) =>
        (int)Math.Ceiling(reclaimWindow.TotalSeconds + Batches(jobs) * new SqlProviderOptions().Advanced.CommandTimeout.TotalSeconds);

    /// <summary>How many reclaim calls <paramref name="jobs"/> orphaned attempts need.</summary>
    internal static int Batches(int jobs) => (jobs + ReclaimStuckJobsCommand.BatchSize - 1) / ReclaimStuckJobsCommand.BatchSize;

    public static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        int repetition,
        CancellationToken ct
    )
    {
        var tag = $"{environment.Provider}-{scenario.Id}-fault-{repetition}";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        var jobCount = scenario.Jobs[environment.Provider];
        var workerCount = scenario.Workers[environment.Provider];
        // A host with fewer processors starts fewer executors by default; its handlers only wait, so it can hold the crowd too.
        int? executors = Fits(jobCount, workerCount, Environment.ProcessorCount) ? null : StartingExecutors(FullDefaultPoolCpus);
        using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
        var jobs = host.Services.GetRequiredService<IJobs>();
        var inputs = Enumerable.Range(0, jobCount).Select(i => new WorkInput($"held-{i}", Boundary: "hold", Witness: true)).ToArray();
        var expected = WorkloadModel.Expected(inputs);
        List<OwnedWorker> workers = [];
        try
        {
            for (var i = 0; i < workerCount; i++)
            {
                workers.Add(OwnedWorker.Start(state, executors: executors, heartbeatSeconds: HeartbeatSeconds, reportReclaims: true));
            }
            await Task.WhenAll(workers.Select(w => w.ReadyAsync(ct)));
            var settings = workers[0].Settings!;
            var drainBound = plan.Deadline(jobCount, settings.LeaseSeconds, state.DrainRate);
            // The jobs start in a sliding window: no more than a wave of them are enqueued and not yet running, so the
            // database takes the claims and first notes at the pace of the writers the harness runs against it elsewhere.
            var wave = ScenarioRunner.Calls(plan, scenario, environment.Provider);
            var stall = plan.Policy("liveness", "stall_seconds");
            var running = 0L;
            var enqueued = 0;
            var ramp = Stopwatch.StartNew();
            var lastGrowth = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            string? stopped = null;
            while (running < jobCount && stopped is null)
            {
                var before = running;
                running = await RunningAsync(state, ct);
                if (running > before)
                {
                    lastGrowth.Restart();
                }
                if (await EndedAsync(state, ct) > 0)
                {
                    stopped = $"A lease lapsed while later jobs were starting: {running} running, and recovery already ended an attempt.";
                }
                else if (lastGrowth.Elapsed.TotalSeconds > stall)
                {
                    stopped = $"No handler started in {stall:0} seconds: {running} running, {enqueued - running} enqueued and not running.";
                }
                else if (ramp.Elapsed.TotalSeconds > drainBound)
                {
                    stopped = $"Only {running} handlers were running after {drainBound} seconds.";
                }
                if (stopped is not null || running == jobCount)
                {
                    break;
                }
                var room = Math.Min(wave - (enqueued - running), jobCount - enqueued);
                if (room >= Math.Min(wave, jobCount - enqueued) / 2 && room > 0)
                {
                    foreach (var chunk in inputs.Skip(enqueued).Take((int)room).Chunk(100))
                    {
                        await jobs.EnqueueJobsAsync(
                            chunk
                                .Select(input => new EnqueueJobRequest(
                                    "verify",
                                    "work",
                                    JobPayload.Json(input, WorkJson.Default.WorkInput),
                                    IdempotencyKey: input.Key
                                ))
                                .ToArray(),
                            ct
                        );
                    }
                    enqueued += (int)room;
                }
                if (ramp.Elapsed - lastReport >= TimeSpan.FromSeconds(5))
                {
                    lastReport = ramp.Elapsed;
                    Console.WriteLine(
                        $"  {tag}: ramp {ramp.Elapsed.TotalSeconds:F0}s | {running}/{jobCount} running | {enqueued} enqueued | wave {wave} | last start {lastGrowth.Elapsed.TotalSeconds:F0}s ago"
                    );
                }
                await Task.Delay(200, ct);
            }
            if (running != jobCount || stopped is not null)
            {
                return CaseResult.Incomplete(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    $"{stopped} The kill would not orphan all {jobCount}."
                );
            }
            Console.WriteLine($"  {tag}: ramp done, {running} running after {ramp.Elapsed.TotalSeconds:F0}s");
            // What an operator waits for runs from the kill: the new workers' start and the lease's expiry are part of it.
            var killedAt = DateTimeOffset.UtcNow;
            var killed = await Task.WhenAll(workers.Select(w => Task.Run(w.Kill, ct)));
            if (killed.Contains(false))
            {
                return CaseResult.Incomplete(scenario.Id, environment.Provider, "fault", "Owned worker termination was not acknowledged.");
            }
            var orphaned = await RunningAsync(state, ct);
            Console.WriteLine(
                $"  {tag}: {running} handlers running at the kill of {workers.Count} workers; {orphaned} attempts left Executing"
            );
            var fault = new FaultEvidence(
                "mass-orphan",
                [.. inputs.Select(i => i.Key)],
                running == jobCount,
                killed.All(k => k),
                false,
                RecordedAtUtc: DateTimeOffset.UtcNow
            );
            List<Check> checks =
            [
                new(
                    "running-at-kill",
                    "trial",
                    running == jobCount && orphaned == jobCount,
                    $"{running} handlers running with a lease when every worker was killed together; {orphaned} attempts left Executing."
                ),
            ];
            List<OwnedWorker> survivors = [];
            for (var i = 0; i < workerCount; i++)
            {
                survivors.Add(OwnedWorker.Start(state, executors: executors, heartbeatSeconds: HeartbeatSeconds, reportReclaims: true));
            }
            workers.AddRange(survivors);
            await Task.WhenAll(survivors.Select(w => w.ReadyAsync(ct)));
            var bound = RecoveryBound(state.ReclaimWindow, jobCount);
            Dictionary<string, Metric> metrics = [];
            try
            {
                await FaultCaseRunner.WaitAsync(async () => await EndedAsync(state, ct) == jobCount, bound, ct);
            }
            catch (TimeoutException)
            {
                var ended = await EndedAsync(state, ct);
                checks.Add(
                    new(
                        "recovery-liveness",
                        "trial",
                        false,
                        $"{ended} of {jobCount} orphaned attempts were recorded {bound} seconds after the new workers were ready "
                            + $"({Batches(jobCount)} batches, a lease and a heartbeat of {state.ReclaimWindow.TotalSeconds:0} seconds, and a command timeout a batch)."
                    )
                );
                bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
                bundle.Write(
                    $"histories/{tag}-fault.json",
                    fault with
                    {
                        Provider = environment.Provider,
                        CaseId = scenario.Id,
                        Repetition = repetition,
                    },
                    VerifyJson.Default.FaultEvidence
                );
                return new(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    repetition,
                    "FAIL",
                    "Observed recovery exceeded its derived bound; the attempts still orphaned are in the ledger.",
                    "UNVERIFIED",
                    "FAIL",
                    "INCOMPLETE",
                    "NOT_MEASURED",
                    new() { ["recovery_bound"] = new(bound, "seconds") },
                    [$"histories/{tag}-checks.json", $"histories/{tag}-fault.json"],
                    Instrumented: true
                );
            }
            fault = fault with { ReclaimObserved = true };
            var reader = new DurableReader(state);
            await plan.DrainAsync(() => reader.UnfinishedRootsAsync(ct), drainBound, ct);
            var actual = await reader.OutcomesAsync(ct);
            checks.AddRange(OutcomeCheck.Reconcile(expected, actual));
            var (recorded, instants, reclaimedAt, finishedAt) = await LedgerAsync(state, ct);
            checks.Add(
                new(
                    "orphaned-once",
                    "trial",
                    recorded.GetValueOrDefault(1) == jobCount && recorded.Count == 1,
                    $"Attempts by how many orphaned or failed events the ledger holds for them: {string.Join(", ", recorded.OrderBy(r => r.Key).Select(r => $"{r.Value} with {r.Key}"))}."
                )
            );
            var recovered = await EndedAsync(state, ct, everyAttempt: true);
            var calls = await ReclaimCalls.ReportedAsync(workers, recovered, ct);
            checks.AddRange(ReclaimCalls.Check(calls, recovered));
            bundle.Write($"histories/{tag}-reclaims.json", new ReclaimEvidence(calls, instants), VerifyJson.Default.ReclaimEvidence);
            bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
            fault = fault with { Provider = environment.Provider, CaseId = scenario.Id, Repetition = repetition };
            bundle.Write($"histories/{tag}-fault.json", fault, VerifyJson.Default.FaultEvidence);
            bundle.Append("faults.jsonl", fault, VerifyJson.Default.FaultEvidence);
            var passed = checks.All(c => c.Passed);
            var covered = OutcomeCheck.FaultCovered(fault, requireReclaim: true);
            metrics["expected_orphaned_attempts"] = new(jobCount, "attempts");
            metrics["running_at_kill"] = new(running, "attempts");
            metrics["worker_processes"] = new(workerCount, "processes");
            metrics["executors_per_worker"] = new(settings.Executors, "executors");
            metrics["worker_heartbeat"] = new(settings.HeartbeatSeconds, "seconds");
            metrics["worker_lease"] = new(settings.LeaseSeconds, "seconds");
            metrics["reclaim_batch_size"] = new(ReclaimStuckJobsCommand.BatchSize, "jobs");
            metrics["reclaim_instants"] = new(instants.Length, "instants");
            metrics["orphaned_at_widest_instant"] = new(
                instants.Select(i => i.Orphaned).DefaultIfEmpty().Max(),
                "attempts",
                Reason: "Diagnostic only: several reclaim calls can share one instant."
            );
            // Stored instants, not the moment this harness looked: recovery can be over before the new workers report ready.
            metrics["kill_to_reclaimed_seconds"] = new(
                (reclaimedAt - killedAt).TotalSeconds,
                "seconds",
                Reason: "From the kill, by this machine's clock, to the instant the ledger stores for the last orphaned attempt."
            );
            metrics["kill_to_terminal_seconds"] = new(
                (finishedAt - killedAt).TotalSeconds,
                "seconds",
                Reason: "From the kill, by this machine's clock, to the instant the database stores for the last job's finish."
            );
            metrics["recovery_bound"] = new(
                bound,
                "seconds",
                Reason: "Allowed from the new workers' readiness until the ledger records every orphaned attempt ended."
            );
            return new(
                scenario.Id,
                environment.Provider,
                "fault",
                repetition,
                !passed ? "FAIL"
                    : covered ? "PASS"
                    : "INCONCLUSIVE",
                !passed ? "Orphan recovery checks failed; exact evidence retained."
                    : covered ? null
                    : "Required injection/reclaim condition was not established.",
                passed ? "PASS" : "FAIL",
                passed ? "PASS" : "UNVERIFIED",
                covered ? "COMPLETE" : "INCOMPLETE",
                "NOT_MEASURED",
                metrics,
                [
                    $"histories/{tag}-checks.json",
                    $"histories/{tag}-fault.json",
                    $"histories/{tag}-reclaims.json",
                    .. bundle.WriteRows(tag, passed && covered, expected, actual),
                ],
                Instrumented: true
            );
        }
        finally
        {
            foreach (var worker in workers)
            {
                worker.Dispose();
            }
        }
    }

    /// <summary>How many of the case's jobs are in their first attempt, Executing under a lease, and wrote the note their handler writes first.</summary>
    private static async Task<long> RunningAsync(OwnedProvider state, CancellationToken ct) =>
        await ScalarAsync(
            state,
            $"""
            SELECT COUNT(*)
            FROM {state.Table("jobs_state")} r
            JOIN {state.Table("jobs")} j ON j.job_id = r.job_id
            JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id
            WHERE d.definition_name = 'work'
              AND r.job_status_code = 50 /* JobStatus.Executing */
              AND r.leased_by_worker_id IS NOT NULL
              AND r.execution_number = 1
              AND EXISTS (SELECT 1 FROM {state.Table("events")} e
                          WHERE e.entity_code = 4 /* EntityKind.Job */ AND e.entity_id = r.job_id
                            AND e.event_code = 15 /* EventCode.JobNoteRecorded */ AND e.execution_number = 1)
            """,
            ct
        );

    /// <summary>
    /// How many attempts the ledger records ended by recovery, orphaned or failed for good: the first attempts, which
    /// are the case's own, or with <paramref name="everyAttempt"/> all of them, which is what the reclaim calls settled.
    /// </summary>
    private static async Task<long> EndedAsync(OwnedProvider state, CancellationToken ct, bool everyAttempt = false) =>
        await ScalarAsync(
            state,
            $"""
            SELECT COUNT(*)
            FROM {state.Table("events")}
            WHERE entity_code = 4 /* EntityKind.Job */
              AND event_code IN (10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)
              {(everyAttempt ? "" : "AND execution_number = 1")}
            """,
            ct
        );

    /// <summary>A stored instant on the UTC clock: SQLite stores epoch milliseconds, the servers return a DateTime.</summary>
    private static DateTimeOffset Utc(object value) =>
        value is DateTime instant
            ? new(DateTime.SpecifyKind(instant, DateTimeKind.Utc))
            : DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(value, CultureInfo.InvariantCulture));

    private static async Task<long> ScalarAsync(OwnedProvider state, string sql, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// How many jobs the ledger holds that many first-attempt endings for, the orphaned events of each instant in the
    /// order of the instants, and the instants stored for the last first-attempt ending and for the last job's finish.
    /// </summary>
    private static async Task<(
        Dictionary<long, long> Recorded,
        ReclaimInstant[] Instants,
        DateTimeOffset ReclaimedAt,
        DateTimeOffset FinishedAt
    )> LedgerAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        Dictionary<long, long> recorded = [];
        await using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = 300;
            command.CommandText = $"""
                SELECT t.endings, COUNT(*)
                FROM (SELECT j.job_id, COUNT(e.event_id) AS endings
                      FROM {state.Table("jobs")} j
                      JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id
                      LEFT JOIN {state.Table("events")} e
                        ON e.entity_code = 4 /* EntityKind.Job */ AND e.entity_id = j.job_id AND e.execution_number = 1
                       AND e.event_code IN (10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)
                      WHERE d.definition_name = 'work'
                      GROUP BY j.job_id) t
                GROUP BY t.endings
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                recorded[Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)] = Convert.ToInt64(
                    reader.GetValue(1),
                    CultureInfo.InvariantCulture
                );
            }
        }
        await using var instants = connection.CreateCommand();
        instants.CommandTimeout = 300;
        instants.CommandText = $"""
            SELECT namespace_id, created_at_utc, COUNT(*)
            FROM {state.Table("events")}
            WHERE entity_code = 4 /* EntityKind.Job */ AND event_code = 10 /* EventCode.JobExecutionOrphaned */
            GROUP BY namespace_id, created_at_utc
            ORDER BY created_at_utc, namespace_id
            """;
        List<ReclaimInstant> histogram = [];
        await using (var counts = await instants.ExecuteReaderAsync(ct))
        {
            while (await counts.ReadAsync(ct))
            {
                histogram.Add(
                    new(
                        Convert.ToInt64(counts.GetValue(0), CultureInfo.InvariantCulture),
                        counts.GetValue(1) is DateTime at
                            ? at.ToString("O", CultureInfo.InvariantCulture)
                            : Convert.ToString(counts.GetValue(1), CultureInfo.InvariantCulture)!,
                        Convert.ToInt64(counts.GetValue(2), CultureInfo.InvariantCulture)
                    )
                );
            }
        }
        await using var ends = connection.CreateCommand();
        ends.CommandTimeout = 300;
        ends.CommandText = $"""
            SELECT (SELECT MAX(e.created_at_utc)
                    FROM {state.Table("events")} e
                    WHERE e.entity_code = 4 /* EntityKind.Job */ AND e.execution_number = 1
                      AND e.event_code IN (10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)),
                   (SELECT MAX(r.modified_at_utc)
                    FROM {state.Table("jobs_state")} r
                    JOIN {state.Table("jobs")} j ON j.job_id = r.job_id
                    JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id
                    WHERE d.definition_name = 'work')
            """;
        await using var instantsRead = await ends.ExecuteReaderAsync(ct);
        await instantsRead.ReadAsync(ct);
        return (recorded, [.. histogram], Utc(instantsRead.GetValue(0)), Utc(instantsRead.GetValue(1)));
    }
}

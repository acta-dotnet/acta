using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Acta.Verify;

/// <summary>
/// Kills one member of an owned three-node cluster while stepped and laned work executes across sessions spread over all
/// three members, records the survivors' progress and recovery time while the stopped member stays down, reconciles every
/// job, and then restarts the stopped member for subsequent trials.
/// </summary>
internal static class NodeStopCase
{
    private const string ObserverAppName = "acta-verify-node-observer";
    private static readonly string[] Tenants = ["acme", "globex", "initech"];

    private sealed record SeedJob(string JobName, WorkInput Work, string? Lane = null);

    public static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        int repetition,
        CancellationToken ct
    )
    {
        if (!environment.IsCluster || environment.ClusterContainerIds.Count < 3 || environment.NodeConnectionStrings.Count < 3)
        {
            return CaseResult.Incomplete(
                scenario.Id,
                environment.Provider,
                "fault",
                "Cluster member stop requires an owned three-node cluster."
            );
        }
        var tag = $"{environment.Provider}-{scenario.Id}-fault-{repetition}";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        var victimIndex = environment.ClusterContainerIds.Count - 1;
        var jobCount = scenario.Jobs[environment.Provider];
        var workerCount = scenario.Workers[environment.Provider];
        var executors = scenario.Executors;
        var stepMs = (int)scenario.Setting("step_ms", environment.Provider);
        long? cockroachVictimNodeId = Protocol.IsCockroach(environment.Provider)
            ? await ReadCockroachNodeIdAsync(state, state.NodeConnectionStrings[victimIndex], ct)
            : null;
        using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
        var jobs = host.Services.GetRequiredService<IJobs>();
        foreach (var tenant in Tenants)
        {
            await host.Services.GetRequiredService<IActaOperations>().Tenants.RegisterAsync(tenant, tenant, ct: ct);
        }
        List<OwnedWorker> workers = [];
        var memberStopped = false;
        var transientReadRetries = 0;
        var bound = plan.Deadline(jobCount, 180, state.DrainRate);
        try
        {
            // Keep the shipped heartbeat and lease timings: a 1s fault heartbeat compresses the lease runway to 2.5s,
            // shorter than Raft leaseholder failover after a cluster member dies.
            for (var i = 0; i < workerCount; i++)
            {
                workers.Add(OwnedWorker.Start(state, executors: executors, heartbeatSeconds: null));
            }
            await Task.WhenAll(workers.Select(w => w.ReadyAsync(ct)));
            var settings = workers[0].Settings!;
            bound = plan.Deadline(jobCount, settings.LeaseSeconds, state.DrainRate);
            var cohort = BuildCohort(jobCount, stepMs);
            var expected = WorkloadModel.Expected(cohort.Select(s => s.Work)).ToArray();
            var acknowledged = 0;
            foreach (var chunk in cohort.Chunk(100))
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
                                    TenantName: i % (2 * Tenants.Length) < Tenants.Length ? Tenants[i % (2 * Tenants.Length)] : null,
                                    Lane: s.Lane
                                )
                        )
                        .ToArray(),
                    ct
                );
                acknowledged += response.Jobs.Count(j => j.Action == EnqueueJobAction.Inserted);
            }
            var waitStart = Stopwatch.StartNew();
            long completedBeforeStop = 0;
            long inFlightAtStop = 0;
            var nodesWithSessions = 0;
            long victimSessions = 0;
            var stopBoundaryReached = false;
            var minCompletedBeforeStop = Math.Max(1, jobCount / 16);
            var maxCompletedBeforeStop = Math.Max(minCompletedBeforeStop + 1, jobCount * 3 / 4);
            while (waitStart.Elapsed < TimeSpan.FromSeconds(45))
            {
                (completedBeforeStop, inFlightAtStop) = await CountProgressAsync(state, ct);
                (nodesWithSessions, victimSessions) = await SessionSpreadAsync(state, victimIndex, cockroachVictimNodeId, ct);
                if (
                    inFlightAtStop > 0
                    && completedBeforeStop >= minCompletedBeforeStop
                    && nodesWithSessions >= environment.ClusterContainerIds.Count
                    && victimSessions > 0
                )
                {
                    stopBoundaryReached = true;
                    break;
                }
                if (completedBeforeStop >= maxCompletedBeforeStop)
                {
                    break;
                }
                await Task.Delay(150, ct);
            }
            if (!stopBoundaryReached)
            {
                return CaseResult.Incomplete(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    $"Could not observe active work spread across all {environment.ClusterContainerIds.Count} members before killing "
                        + $"member {victimIndex + 1} (completed={completedBeforeStop}/{jobCount}, in_flight={inFlightAtStop}, "
                        + $"nodes_with_sessions={nodesWithSessions}, victim_sessions={victimSessions})."
                );
            }
            Console.WriteLine(
                $"  {tag}: stopping member {victimIndex + 1}/{environment.ClusterContainerIds.Count} "
                    + $"(completed {completedBeforeStop}/{jobCount}, in-flight {inFlightAtStop}, "
                    + $"sessions on {nodesWithSessions} nodes, {victimSessions} on victim)"
            );
            var beforeKillDbUtc = await ReadDbUtcAsync(state, state.NodeConnectionStrings[0], ct);
            var stoppedAt = Stopwatch.GetTimestamp();
            await environment.StopClusterMemberAsync(victimIndex, ct);
            memberStopped = true;
            var killCompletedAt = Stopwatch.GetTimestamp();
            var killCompletedDbUtc = beforeKillDbUtc + Stopwatch.GetElapsedTime(stoppedAt, killCompletedAt);
            var fault = new FaultEvidence(
                $"cluster-member-{victimIndex + 1}-kill",
                [$"member-{victimIndex + 1}"],
                true,
                true,
                false,
                Provider: environment.Provider,
                CaseId: scenario.Id,
                Repetition: repetition,
                RecordedAtUtc: DateTimeOffset.UtcNow
            );
            double? firstSurvivorProgressSeconds = null;
            var maxStallAfterStopSeconds = 0.0;
            var lastProgressAt = killCompletedAt;
            long lastTerminalAfterKill = 0;
            long totalTerminal = completedBeforeStop;
            long terminalAfterKill = 0;
            var drained = false;
            var recoveryDeadline = killCompletedAt + bound * Stopwatch.Frequency;
            while (Stopwatch.GetTimestamp() < recoveryDeadline)
            {
                var (ok, sample) = await TryRecoveryReadAsync(
                    () => CountProgressAfterKillAsync(state, killCompletedDbUtc, ct),
                    recoveryDeadline
                );
                if (!ok)
                {
                    break;
                }
                (totalTerminal, terminalAfterKill) = sample;
                if (terminalAfterKill > lastTerminalAfterKill)
                {
                    var now = Stopwatch.GetTimestamp();
                    firstSurvivorProgressSeconds ??= Stopwatch.GetElapsedTime(killCompletedAt, now).TotalSeconds;
                    maxStallAfterStopSeconds = Math.Max(
                        maxStallAfterStopSeconds,
                        Stopwatch.GetElapsedTime(lastProgressAt, now).TotalSeconds
                    );
                    lastProgressAt = now;
                    lastTerminalAfterKill = terminalAfterKill;
                }
                if (totalTerminal >= jobCount)
                {
                    drained = true;
                    break;
                }
                await Task.Delay(100, ct);
            }
            maxStallAfterStopSeconds = Math.Max(maxStallAfterStopSeconds, Stopwatch.GetElapsedTime(lastProgressAt).TotalSeconds);
            var survivorDrainSeconds = Stopwatch.GetElapsedTime(killCompletedAt).TotalSeconds;
            var completedBySurvivors = terminalAfterKill;
            completedBeforeStop = Math.Max(0, totalTerminal - terminalAfterKill);
            var reader = new DurableReader(state);
            var readDeadline = Math.Max(recoveryDeadline, Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency);
            var (rowsOk, rows) = await TryRecoveryReadAsync(() => reader.ReadAsync(null, ct), readDeadline);
            var (stepsOk, steps) = rowsOk
                ? await TryRecoveryReadAsync(() => reader.StepsAsync(null, ct), readDeadline)
                : (false, Array.Empty<StepObservation>());
            if (!rowsOk || !stepsOk)
            {
                return CaseResult.Incomplete(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    $"Surviving members remained unreachable for durable reconciliation after stopping member {victimIndex + 1}."
                );
            }
            var actual = DurableReader.Outcomes(rows, steps);
            var retriedJobs = rows.Count(r => r.ExecutionNumber > 1);
            fault = fault with { ReclaimObserved = retriedJobs > 0 };
            var outcomeChecks = OutcomeCheck.Reconcile(expected, actual);
            List<Check> checks =
            [
                .. outcomeChecks,
                new(
                    "sessions-spread-across-members",
                    "cluster",
                    nodesWithSessions == environment.ClusterContainerIds.Count && victimSessions > 0,
                    $"Sessions observed on {nodesWithSessions} of {environment.ClusterContainerIds.Count} members "
                        + $"({victimSessions} on stopped member)."
                ),
                new(
                    "member-stopped-during-work",
                    "cluster",
                    inFlightAtStop > 0 && completedBySurvivors > 0,
                    $"Stopped member {victimIndex + 1} with {inFlightAtStop} in-flight jobs; "
                        + $"surviving members completed {completedBySurvivors} remaining jobs."
                ),
                new(
                    "survivors-recovered",
                    "cluster",
                    drained && firstSurvivorProgressSeconds is not null,
                    drained && firstSurvivorProgressSeconds is { } recovered
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"Survivors resumed progress in {recovered:F2}s and drained {completedBySurvivors} jobs "
                                + $"in {survivorDrainSeconds:F2}s (max stall {maxStallAfterStopSeconds:F2}s, retried jobs {retriedJobs})."
                        )
                        : $"Survivors did not finish all {jobCount} jobs within {bound}s "
                            + $"(terminal={totalTerminal}, post_stop={completedBySurvivors})."
                ),
            ];
            bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
            bundle.Write($"histories/{tag}-fault.json", fault, VerifyJson.Default.FaultEvidence);
            bundle.Append("faults.jsonl", fault, VerifyJson.Default.FaultEvidence);
            var unresolved = actual
                .Where(o => o.Status is not ("Succeeded" or "Failed" or "Cancelled"))
                .Select(o => o.Key)
                .ToHashSet(StringComparer.Ordinal);
            var safe = OutcomeCheck.SafetyFailures(outcomeChecks, unresolved, _ => true).Length == 0;
            var safety =
                !safe ? "FAIL"
                : unresolved.Count > 0 ? "UNVERIFIED"
                : "PASS";
            var live = drained && unresolved.Count == 0;
            var covered =
                nodesWithSessions == environment.ClusterContainerIds.Count
                && victimSessions > 0
                && inFlightAtStop > 0
                && completedBySurvivors > 0;
            var status =
                !safe || !live ? "FAIL"
                : covered ? "PASS"
                : "INCONCLUSIVE";
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  {tag}: survivors completed {completedBySurvivors} jobs in {survivorDrainSeconds:F2}s "
                        + $"(first progress {firstSurvivorProgressSeconds ?? -1:F2}s, "
                        + $"max stall {maxStallAfterStopSeconds:F2}s, retried {retriedJobs})"
                )
            );
            var summaryReason =
                !safe ? "Cluster member stop outcome check failed; exact identities retained."
                : !live ? $"Surviving members did not drain all {jobCount} jobs within {bound}s."
                : !covered ? "Cluster member stop did not establish live work spread across all members and post-stop survivor completions."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Stopped member {victimIndex + 1} during work; survivors resumed in {firstSurvivorProgressSeconds:F2}s "
                        + $"and finished {completedBySurvivors} jobs in {survivorDrainSeconds:F2}s."
                );
            return new(
                scenario.Id,
                environment.Provider,
                "fault",
                repetition,
                status,
                summaryReason,
                safety,
                live ? "PASS" : "FAIL",
                covered ? "COMPLETE" : "INCOMPLETE",
                "NOT_MEASURED",
                new()
                {
                    ["cluster_members"] = new(environment.ClusterContainerIds.Count, "nodes"),
                    ["stopped_member_index"] = new(victimIndex, "index"),
                    ["nodes_with_sessions_before_stop"] = new(nodesWithSessions, "nodes"),
                    ["victim_sessions_before_stop"] = new(victimSessions, "sessions"),
                    ["intended_roots"] = new(jobCount, "roots"),
                    ["acknowledged_roots"] = new(acknowledged, "roots"),
                    ["completed_before_stop"] = new(completedBeforeStop, "roots"),
                    ["in_flight_at_stop"] = new(inFlightAtStop, "roots"),
                    ["completed_by_survivors"] = new(completedBySurvivors, "roots"),
                    ["time_to_recover_seconds"] = firstSurvivorProgressSeconds is { } recover
                        ? new(recover, "seconds")
                        : Metric.Missing("seconds", "Surviving members recorded no post-stop completions within the recovery deadline."),
                    ["max_stall_after_stop_seconds"] = new(maxStallAfterStopSeconds, "seconds"),
                    ["survivor_drain_seconds"] = new(survivorDrainSeconds, "seconds"),
                    ["survivor_completion_rate"] = new(
                        survivorDrainSeconds > 0 ? completedBySurvivors / survivorDrainSeconds : 0,
                        "roots/second"
                    ),
                    ["retried_jobs"] = new(retriedJobs, "jobs"),
                    ["controller_recovery_read_retries"] = new(transientReadRetries, "retries"),
                },
                [
                    $"histories/{tag}-checks.json",
                    $"histories/{tag}-fault.json",
                    .. bundle.WriteRows(tag, status == "PASS", expected, actual),
                ]
            );
        }
        finally
        {
            foreach (var worker in workers)
            {
                worker.Dispose();
            }
            if (memberStopped && !ct.IsCancellationRequested)
            {
                Console.WriteLine($"  {tag}: restarting stopped cluster member {victimIndex + 1} to restore full membership.");
                await environment.StartClusterMemberAsync(victimIndex, ct);
            }
        }

        async Task<(bool Ok, T Value)> TryRecoveryReadAsync<T>(Func<Task<T>> query, long deadline)
        {
            while (true)
            {
                try
                {
                    return (true, await query());
                }
                catch (Exception ex) when (ex is DbException or TimeoutException or SocketException or IOException)
                {
                    if (Stopwatch.GetTimestamp() >= deadline)
                    {
                        return (false, default!);
                    }
                    transientReadRetries++;
                    await Task.Delay(100, ct);
                }
            }
        }
    }

    private static SeedJob[] BuildCohort(int jobCount, int stepMs)
    {
        var lanedCount = jobCount <= 1 ? 0 : Math.Min(jobCount - 1, Math.Max(6, jobCount / 5));
        var steppedCount = jobCount - lanedCount;
        const int laneCount = 6;
        List<SeedJob> cohort = [];
        for (var i = 0; i < steppedCount; i++)
        {
            cohort.Add(new("slow-success", new($"stepped-{i}", Steps: 3, WorkMs: stepMs)));
        }
        for (var i = 0; i < lanedCount; i++)
        {
            cohort.Add(new("laned", new($"laned-{i}", Steps: 2, WorkMs: stepMs), Lane: $"lane-{i % laneCount}"));
        }
        return [.. cohort];
    }

    private static string ObserverConnectionString(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = ObserverAppName, Pooling = false }.ToString();

    private static async Task<long> ReadCockroachNodeIdAsync(OwnedProvider state, string nodeConnectionString, CancellationToken ct)
    {
        await using var connection = await state.OpenDirectAsync(ObserverConnectionString(nodeConnectionString), ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT node_id FROM [SHOW LOCAL SESSIONS] LIMIT 1;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<DateTime> ReadDbUtcAsync(OwnedProvider state, string nodeConnectionString, CancellationToken ct)
    {
        await using var connection = await state.OpenDirectAsync(ObserverConnectionString(nodeConnectionString), ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT clock_timestamp();";
        var raw = await command.ExecuteScalarAsync(ct);
        return raw is DateTime utc ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : Convert.ToDateTime(raw, CultureInfo.InvariantCulture);
    }

    private static async Task<(long Terminal, long Executing)> CountProgressAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenDirectAsync(ObserverConnectionString(state.ConnectionString), ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(SUM(CASE WHEN r.job_status_code IN ("
            + "100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */"
            + ") THEN 1 ELSE 0 END), 0), "
            + "COALESCE(SUM(CASE WHEN r.job_status_code = 50 /* JobStatusCode.Executing */ THEN 1 ELSE 0 END), 0) "
            + $"FROM {state.Table("jobs_state")} r JOIN {state.Table("jobs")} j ON j.job_id = r.job_id "
            + $"JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id "
            + "WHERE d.definition_name NOT LIKE 'sys.%';";
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)
        );
    }

    private static async Task<(long TotalTerminal, long TerminalAfterKill)> CountProgressAfterKillAsync(
        OwnedProvider state,
        DateTime killUtc,
        CancellationToken ct
    )
    {
        await using var connection = await state.OpenDirectAsync(ObserverConnectionString(state.ConnectionString), ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(SUM(CASE WHEN r.job_status_code IN ("
            + "100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */"
            + ") THEN 1 ELSE 0 END), 0), "
            + "COALESCE(SUM(CASE WHEN r.job_status_code IN ("
            + "100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */"
            + ") AND r.modified_at_utc > @killUtc THEN 1 ELSE 0 END), 0) "
            + $"FROM {state.Table("jobs_state")} r JOIN {state.Table("jobs")} j ON j.job_id = r.job_id "
            + $"JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id "
            + "WHERE d.definition_name NOT LIKE 'sys.%';";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@killUtc";
        parameter.Value = DateTime.SpecifyKind(killUtc, DateTimeKind.Utc);
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (
            Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
            Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)
        );
    }

    private static async Task<(int NodesWithSessions, long VictimSessions)> SessionSpreadAsync(
        OwnedProvider state,
        int victimIndex,
        long? cockroachVictimNodeId,
        CancellationToken ct
    )
    {
        if (Protocol.IsCockroach(state.Provider))
        {
            await using var connection = await state.OpenDirectAsync(
                ObserverConnectionString(state.NodeConnectionStrings[0]),
                ct,
                pooling: false
            );
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT node_id, COUNT(*) FROM [SHOW CLUSTER SESSIONS] "
                + $"WHERE COALESCE(application_name, '') <> '{ObserverAppName}' GROUP BY node_id;";
            var nodes = 0;
            long victim = 0;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var nodeId = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                var count = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
                if (count > 0)
                {
                    nodes++;
                    if (nodeId == cockroachVictimNodeId)
                    {
                        victim = count;
                    }
                }
            }
            return (nodes, victim);
        }
        var activeNodes = 0;
        long victimCount = 0;
        for (var i = 0; i < state.NodeConnectionStrings.Count; i++)
        {
            await using var connection = await state.OpenDirectAsync(
                ObserverConnectionString(state.NodeConnectionStrings[i]),
                ct,
                pooling: false
            );
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() "
                + $"AND pid <> pg_backend_pid() AND COALESCE(application_name, '') <> '{ObserverAppName}';";
            var count = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            if (count > 0)
            {
                activeNodes++;
                if (i == victimIndex)
                {
                    victimCount = count;
                }
            }
        }
        return (activeNodes, victimCount);
    }
}

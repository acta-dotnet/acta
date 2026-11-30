using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Acta.Verify;

/// <summary>
/// Compares the database timestamps and event ids of a failure on attempt 1 written through one cluster member against
/// the success on attempt 2 written through another member, covering all three ordered node pairs in both controlled
/// sequential handoff and tight concurrent cross-node wakeup.
/// </summary>
internal static class CrossNodeStampCase
{
    private static readonly (int FailNode, int SucceedNode)[] OrderedPairs = [(0, 1), (1, 2), (2, 0)];

    internal sealed record EventStampRow(
        long JobId,
        string Key,
        long EventId,
        int EventCode,
        long ExecutionNumber,
        int WorkerId,
        DateTime CreatedAtUtc
    );

    internal static (int Controlled, int Concurrent) SplitCounts(int jobCount)
    {
        var controlled = jobCount < 6 ? jobCount : jobCount / 2;
        return (controlled, jobCount - controlled);
    }

    public static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        CancellationToken ct
    )
    {
        if (!environment.IsCluster || environment.NodeConnectionStrings.Count < 3)
        {
            return CaseResult.Incomplete(
                scenario.Id,
                environment.Provider,
                "verify",
                "Cross-node stamp comparison requires an owned three-node cluster."
            );
        }
        var tag = $"{environment.Provider}-{scenario.Id}-verify";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        var jobCount = scenario.Jobs[environment.Provider];
        var (controlledCount, concurrentCount) = SplitCounts(jobCount);
        using var clientHost = await RuntimeHost.StartAsync(
            state.Provider,
            state.ConnectionString,
            state.Schema,
            worker: false,
            migrate: true,
            ct
        );
        // Stretch retry backoff so attempt 2 runs only when explicitly rescheduled onto the target node.
        var operations = clientHost.Services.GetRequiredService<IActaOperations>();
        var definition = await operations.Definitions.GetAsync("verify", "work", ct)
            ?? throw new InvalidOperationException("Missing workload definition.");
        await operations.Definitions.UpdateOverridesAsync("verify", "work", definition.Version, new(Backoff: "10m..10m"), ct: ct);

        Dictionary<int, int> workerNodeById = [];
        List<WorkInput> allInputs = [];
        Dictionary<string, string> phaseByKey = new(StringComparer.Ordinal);
        var allDrained = true;

        // Phase 1: controlled sequential cross-node pairs across n1->n2, n2->n3, n3->n1.
        var basePerPair = controlledCount / OrderedPairs.Length;
        var remainder = controlledCount % OrderedPairs.Length;
        for (var pairIndex = 0; pairIndex < OrderedPairs.Length && allDrained; pairIndex++)
        {
            var batchSize = basePerPair + (pairIndex < remainder ? 1 : 0);
            if (batchSize == 0)
            {
                continue;
            }
            var (failNode, succeedNode) = OrderedPairs[pairIndex];
            var batchInputs = Enumerable
                .Range(0, batchSize)
                .Select(i => new WorkInput($"seq-n{failNode + 1}-to-n{succeedNode + 1}-{i}", Failures: 1))
                .ToArray();
            allInputs.AddRange(batchInputs);
            foreach (var input in batchInputs)
            {
                phaseByKey[input.Key] = "sequential";
            }
            var bound = plan.Deadline(batchSize, 0, state.DrainRate);
            long[] batchJobIds;
            var failDrained = false;
            var (failWorker, _) = await StartPinnedWorkerAsync(failNode, Math.Clamp(batchSize, 4, 16));
            try
            {
                batchJobIds = await EnqueueBatchAsync(failWorker.Services.GetRequiredService<IJobs>(), batchInputs, ct);
                failDrained = await WaitForPhaseAsync(batchJobIds, waitForSuccess: false, bound);
            }
            finally
            {
                await StopAndDisposeAsync(failWorker);
            }
            if (!failDrained)
            {
                allDrained = false;
                break;
            }
            var (succeedWorker, _) = await StartPinnedWorkerAsync(succeedNode, Math.Clamp(batchSize, 4, 16));
            try
            {
                var succeedJobs = succeedWorker.Services.GetRequiredService<IJobs>();
                foreach (var jobId in batchJobIds)
                {
                    await succeedJobs.RescheduleAsync(JobLookup.ById(jobId), ct: ct);
                }
                if (!await WaitForPhaseAsync(batchJobIds, waitForSuccess: true, bound))
                {
                    allDrained = false;
                }
            }
            finally
            {
                await StopAndDisposeAsync(succeedWorker);
            }
        }

        // Phase 2: tight back-to-back cross-node pairs with all three pinned workers live at once.
        if (allDrained && concurrentCount > 0)
        {
            var concInputs = Enumerable.Range(0, concurrentCount).Select(i => new WorkInput($"conc-{i}", Failures: 1)).ToArray();
            List<IHost> fleet = [];
            try
            {
                for (var nodeIndex = 0; nodeIndex < 3; nodeIndex++)
                {
                    var (worker, _) = await StartPinnedWorkerAsync(nodeIndex, executors: 4);
                    fleet.Add(worker);
                }
                var bound = plan.Deadline(concurrentCount, 0, state.DrainRate);
                var deadline = Stopwatch.StartNew();
                for (var i = 0; i < concurrentCount; i++)
                {
                    if (deadline.Elapsed >= TimeSpan.FromSeconds(bound))
                    {
                        allDrained = false;
                        break;
                    }
                    var failNode = i % 3;
                    allInputs.Add(concInputs[i]);
                    phaseByKey[concInputs[i].Key] = "concurrent";
                    var enqueued = await fleet[failNode]
                        .Services.GetRequiredService<IJobs>()
                        .EnqueueAsync(
                            new EnqueueJobRequest(
                                "verify",
                                "work",
                                JobPayload.Json(concInputs[i], WorkJson.Default.WorkInput),
                                IdempotencyKey: concInputs[i].Key
                            ),
                            ct
                        );
                    long[] single = [enqueued.JobId];
                    var rescheduled = false;
                    var completed = false;
                    while (deadline.Elapsed < TimeSpan.FromSeconds(bound))
                    {
                        var states = await ReadJobStatesAsync(state, single, ct);
                        if (states.TryGetValue(enqueued.JobId, out var jobState))
                        {
                            if (IsTerminal(jobState.Status))
                            {
                                completed = true;
                                break;
                            }
                            if (!rescheduled && jobState.Status == 10 && jobState.ExecutionNumber == 1)
                            {
                                rescheduled = true;
                                var actualFailWorker = await ReadAttempt1WorkerIdAsync(state, enqueued.JobId, ct);
                                var actualFailNode = actualFailWorker is { } id ? workerNodeById.GetValueOrDefault(id, 0) : 0;
                                var succeedNode = actualFailNode > 0 ? actualFailNode % 3 : (failNode + 1) % 3;
                                await fleet[succeedNode]
                                    .Services.GetRequiredService<IJobs>()
                                    .RescheduleAsync(JobLookup.ById(enqueued.JobId), ct: ct);
                            }
                        }
                        await Task.Delay(5, ct);
                    }
                    if (!completed)
                    {
                        allDrained = false;
                        break;
                    }
                }
            }
            finally
            {
                await Task.WhenAll(fleet.Select(StopAndDisposeAsync));
            }
        }

        var expected = WorkloadModel.Expected(allInputs).ToArray();
        var reader = new DurableReader(state);
        var rows = await reader.ReadAsync(null, ct);
        var steps = await reader.StepsAsync(null, ct);
        var actual = DurableReader.Outcomes(rows, steps);
        var eventRows = await ReadEventStampsAsync(state, ct);
        var observations = BuildObservations(eventRows, workerNodeById, phaseByKey);
        var crossNode = observations.Where(o => o.FailNode > 0 && o.SucceedNode > 0 && o.FailNode != o.SucceedNode).ToArray();
        var controlledCrossNode = crossNode.Count(o => o.Phase == "sequential");
        var concurrentCrossNode = crossNode.Count(o => o.Phase == "concurrent");
        var distinctPairs = crossNode.Select(o => (o.FailNode, o.SucceedNode)).Distinct().Count();
        var monotonic = crossNode.Count(o => o.StampDeltaMs > 0);
        var equal = crossNode.Count(o => o.StampDeltaMs == 0);
        var backwards = crossNode.Count(o => o.StampDeltaMs < 0);
        var alertOrderPreserved = crossNode.Count(o => o.AlertOrderPreserved);
        var eventIdInverted = crossNode.Count(o => o.EventIdInverted);
        var deltas = crossNode.Select(o => o.StampDeltaMs).Order().ToArray();
        double? minDeltaMs = deltas.Length > 0 ? deltas[0] : null;
        double? medianDeltaMs = deltas.Length > 0 ? Median(deltas) : null;
        double? maxDeltaMs = deltas.Length > 0 ? deltas[^1] : null;
        var concurrentDeltas = crossNode.Where(o => o.Phase == "concurrent").Select(o => o.StampDeltaMs).Order().ToArray();
        double? minConcurrentDeltaMs = concurrentDeltas.Length > 0 ? concurrentDeltas[0] : null;
        var maxBackstepMs = backwards > 0 ? Math.Abs(deltas[0]) : 0.0;

        var outcomeChecks = OutcomeCheck.Reconcile(expected, actual);
        var concurrentSuffix = minConcurrentDeltaMs is { } minConc
            ? string.Create(CultureInfo.InvariantCulture, $" (concurrent min={minConc:F2}ms)")
            : "";
        var deltaSummary =
            minDeltaMs is { } minVal && medianDeltaMs is { } medVal && maxDeltaMs is { } maxVal
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"delta_ms min={minVal:F2} median={medVal:F2} max={maxVal:F2}{concurrentSuffix}"
                )
                : "delta_ms unavailable";
        var observationDetail = string.Create(
            CultureInfo.InvariantCulture,
            $"Compared {crossNode.Length} cross-node failure->success pairs ({controlledCrossNode} sequential, "
                + $"{concurrentCrossNode} concurrent) across {distinctPairs} ordered node pairs: "
                + $"monotonic={monotonic}, equal={equal}, backwards={backwards}, "
                + $"alert_order_preserved={alertOrderPreserved}/{crossNode.Length}, event_id_inverted={eventIdInverted}, "
                + $"{deltaSummary}. Local containers share the host kernel clock."
        );
        var covered =
            observations.Length == jobCount
            && controlledCrossNode == controlledCount
            && distinctPairs >= OrderedPairs.Length
            && (concurrentCount == 0 || concurrentCrossNode > 0);
        List<Check> checks =
        [
            .. outcomeChecks,
            new(
                "cross-node-event-pairs",
                "cluster",
                covered,
                $"Observed {observations.Length}/{jobCount} failure+success event pairs, "
                    + $"{controlledCrossNode}/{controlledCount} controlled and {concurrentCrossNode}/{concurrentCount} concurrent "
                    + $"cross-node pairs across {distinctPairs} ordered node pairs."
            ),
            new("cross-node-stamp-comparison", "observation", crossNode.Length > 0, observationDetail),
        ];
        bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
        bundle.Write($"histories/{tag}-stamps.json", observations, VerifyJson.Default.CrossNodeStampObservationArray);

        var unresolved = actual
            .Where(o => o.Status is not ("Succeeded" or "Failed" or "Cancelled"))
            .Select(o => o.Key)
            .ToHashSet(StringComparer.Ordinal);
        var actualKeys = actual.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var missingAny = expected.Any(e => !actualKeys.Contains(e.Key));
        var safe = OutcomeCheck.SafetyFailures(outcomeChecks, unresolved, _ => true).Length == 0;
        var safety =
            !safe ? "FAIL"
            : unresolved.Count > 0 ? "UNVERIFIED"
            : "PASS";
        var live = allDrained && unresolved.Count == 0 && expected.Length == jobCount && !missingAny;
        var status =
            !safe || !live ? "FAIL"
            : covered ? "PASS"
            : "INCONCLUSIVE";
        Console.WriteLine($"  {tag}: {observationDetail}");

        Dictionary<string, Metric> metrics = new()
        {
            ["intended_roots"] = new(jobCount, "roots"),
            ["observed_event_pairs"] = new(observations.Length, "pairs"),
            ["cross_node_pairs"] = new(crossNode.Length, "pairs"),
            ["controlled_cross_node_pairs"] = new(controlledCrossNode, "pairs"),
            ["concurrent_cross_node_pairs"] = new(concurrentCrossNode, "pairs"),
            ["distinct_node_pairs"] = new(distinctPairs, "pairs"),
            ["monotonic_stamp_pairs"] = new(monotonic, "pairs"),
            ["equal_stamp_pairs"] = new(equal, "pairs"),
            ["backwards_stamp_pairs"] = new(backwards, "pairs"),
            ["alert_order_preserved_pairs"] = new(alertOrderPreserved, "pairs"),
            ["event_id_inverted_pairs"] = new(eventIdInverted, "pairs"),
            ["min_stamp_delta_ms"] = minDeltaMs is { } minMs
                ? new(minMs, "milliseconds")
                : Metric.Missing("milliseconds", "No cross-node pairs were observed."),
            ["median_stamp_delta_ms"] = medianDeltaMs is { } medMs
                ? new(medMs, "milliseconds")
                : Metric.Missing("milliseconds", "No cross-node pairs were observed."),
            ["max_stamp_delta_ms"] = maxDeltaMs is { } maxMs
                ? new(maxMs, "milliseconds")
                : Metric.Missing("milliseconds", "No cross-node pairs were observed."),
            ["max_backstep_ms"] = new(maxBackstepMs, "milliseconds"),
        };
        if (minConcurrentDeltaMs is { } concMin)
        {
            metrics["min_concurrent_stamp_delta_ms"] = new(concMin, "milliseconds");
        }

        return new(
            scenario.Id,
            environment.Provider,
            "verify",
            1,
            status,
            !safe ? "Cross-node stamp comparison outcome check failed; exact identities retained."
                : !live
                    ? $"Jobs did not all finish within the recovery bound "
                        + $"(enqueued={expected.Length}/{jobCount}, unresolved={unresolved.Count})."
                : !covered
                    ? $"Cross-node stamp comparison fell short of coverage (pairs={observations.Length}/{jobCount}, "
                        + $"sequential={controlledCrossNode}/{controlledCount}, concurrent={concurrentCrossNode}/{concurrentCount}, "
                        + $"distinct_node_pairs={distinctPairs}/{OrderedPairs.Length})."
                : observationDetail,
            safety,
            live ? "PASS" : "FAIL",
            covered ? "COMPLETE" : "INCOMPLETE",
            "NOT_MEASURED",
            metrics,
            [$"histories/{tag}-checks.json", $"histories/{tag}-stamps.json", .. bundle.WriteRows(tag, status == "PASS", expected, actual)]
        );

        async Task<(IHost Worker, int WorkerId)> StartPinnedWorkerAsync(int nodeIndex, int executors)
        {
            var before = await ReadWorkerIdsAsync(state, ct);
            var worker = await RuntimeHost.StartAsync(
                state.Provider,
                state.NodeConnectionStrings[nodeIndex],
                state.Schema,
                worker: true,
                migrate: false,
                ct,
                executors: executors,
                workerNamespace: "verify"
            );
            try
            {
                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(30))
                {
                    var after = await ReadWorkerIdsAsync(state, ct);
                    after.ExceptWith(before);
                    if (after.Count == 1)
                    {
                        var workerId = after.First();
                        workerNodeById[workerId] = nodeIndex + 1;
                        return (worker, workerId);
                    }
                    await Task.Delay(50, ct);
                }
                throw new TimeoutException($"Pinned worker on node {nodeIndex + 1} did not register a worker row.");
            }
            catch
            {
                await StopAndDisposeAsync(worker);
                throw;
            }
        }

        async Task<bool> WaitForPhaseAsync(long[] jobIds, bool waitForSuccess, int boundSeconds)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(boundSeconds))
            {
                var states = await ReadJobStatesAsync(state, jobIds, ct);
                var done = waitForSuccess
                    ? states.Values.Count(s => IsTerminal(s.Status))
                    : states.Values.Count(s => (s.Status == 10 && s.ExecutionNumber == 1) || IsTerminal(s.Status));
                if (done == jobIds.Length)
                {
                    return true;
                }
                await Task.Delay(25, ct);
            }
            return false;
        }
    }

    private static bool IsTerminal(int status) => status is 100 or 200 or 220;

    private static async Task<long[]> EnqueueBatchAsync(IJobs jobs, WorkInput[] inputs, CancellationToken ct)
    {
        var response = await jobs.EnqueueJobsAsync(
            inputs
                .Select(input => new EnqueueJobRequest(
                    "verify",
                    "work",
                    JobPayload.Json(input, WorkJson.Default.WorkInput),
                    IdempotencyKey: input.Key
                ))
                .ToArray(),
            ct
        );
        return response.Jobs.Select(j => j.JobId).ToArray();
    }

    private static async Task StopAndDisposeAsync(IHost host)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StopAsync(timeout.Token);
        }
        catch (Exception) { }
        finally
        {
            host.Dispose();
        }
    }

    private static async Task<HashSet<int>> ReadWorkerIdsAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT worker_id FROM {state.Table("workers")};";
        HashSet<int> ids = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
        }
        return ids;
    }

    private static async Task<int?> ReadAttempt1WorkerIdAsync(OwnedProvider state, long jobId, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT worker_id FROM {state.Table("events")} "
            + "WHERE entity_code = 4 /* EntityCode.Job */ AND entity_id = @jobId "
            + "AND event_code = 9 /* EventCode.JobExecutionFailed */ AND execution_number = 1 LIMIT 1;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@jobId";
        parameter.Value = jobId;
        command.Parameters.Add(parameter);
        var raw = await command.ExecuteScalarAsync(ct);
        return raw is null or DBNull ? null : Convert.ToInt32(raw, CultureInfo.InvariantCulture);
    }

    private static async Task<Dictionary<long, (int Status, long ExecutionNumber)>> ReadJobStatesAsync(
        OwnedProvider state,
        long[] jobIds,
        CancellationToken ct
    )
    {
        if (jobIds.Length == 0)
        {
            return [];
        }
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var names = new string[jobIds.Length];
        for (var i = 0; i < jobIds.Length; i++)
        {
            names[i] = $"@j{i}";
            var p = command.CreateParameter();
            p.ParameterName = names[i];
            p.Value = jobIds[i];
            command.Parameters.Add(p);
        }
        command.CommandText =
            $"SELECT job_id, job_status_code, execution_number FROM {state.Table("jobs_state")} "
            + $"WHERE job_id IN ({string.Join(',', names)});";
        Dictionary<long, (int Status, long ExecutionNumber)> result = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result[reader.GetInt64(0)] = (
                Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)
            );
        }
        return result;
    }

    private static async Task<List<EventStampRow>> ReadEventStampsAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct, pooling: false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT j.job_id, j.idempotency_key, e.event_id, e.event_code, e.execution_number, e.worker_id, e.created_at_utc "
            + $"FROM {state.Table("events")} e "
            + $"JOIN {state.Table("jobs")} j ON j.job_id = e.entity_id "
            + $"JOIN {state.Table("definitions")} d ON d.definition_id = j.definition_id "
            + "WHERE e.entity_code = 4 /* EntityCode.Job */ "
            + "AND d.definition_name = 'work' "
            + "AND e.event_code IN (9 /* EventCode.JobExecutionFailed */, 11 /* EventCode.JobExecutionSucceeded */) "
            + "ORDER BY j.job_id, e.execution_number, e.event_id;";
        List<EventStampRow> rows = [];
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rawStamp = reader.GetValue(6);
            var utc = rawStamp is DateTime dt
                ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                : DateTime.SpecifyKind(Convert.ToDateTime(rawStamp, CultureInfo.InvariantCulture), DateTimeKind.Utc);
            rows.Add(
                new(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                    Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
                    utc
                )
            );
        }
        return rows;
    }

    internal static CrossNodeStampObservation[] BuildObservations(
        List<EventStampRow> rows,
        Dictionary<int, int> workerNodeById,
        Dictionary<string, string> phaseByKey
    )
    {
        List<CrossNodeStampObservation> observations = [];
        foreach (var group in rows.GroupBy(r => r.JobId))
        {
            var fail = group.FirstOrDefault(r => r.EventCode == 9 && r.ExecutionNumber == 1);
            var succ = group.FirstOrDefault(r => r.EventCode == 11 && r.ExecutionNumber == 2);
            if (fail is null || succ is null)
            {
                continue;
            }
            var failNode = workerNodeById.GetValueOrDefault(fail.WorkerId, 0);
            var succeedNode = workerNodeById.GetValueOrDefault(succ.WorkerId, 0);
            var deltaMs = (succ.CreatedAtUtc - fail.CreatedAtUtc).TotalMilliseconds;
            var alertOrderOk =
                succ.CreatedAtUtc > fail.CreatedAtUtc
                || (
                    succ.CreatedAtUtc == fail.CreatedAtUtc
                    && (
                        succ.ExecutionNumber > fail.ExecutionNumber
                        || (succ.ExecutionNumber == fail.ExecutionNumber && succ.EventId > fail.EventId)
                    )
                );
            observations.Add(
                new(
                    fail.Key,
                    phaseByKey.GetValueOrDefault(fail.Key, "unknown"),
                    failNode,
                    succeedNode,
                    fail.EventId,
                    succ.EventId,
                    fail.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    succ.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                    deltaMs,
                    alertOrderOk,
                    succ.EventId < fail.EventId
                )
            );
        }
        return [.. observations];
    }

    internal static double Median(double[] sorted) =>
        sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2.0;
}

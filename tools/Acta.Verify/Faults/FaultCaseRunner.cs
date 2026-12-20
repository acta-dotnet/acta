using System.Data.Common;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

internal static class FaultCaseRunner
{
    /// <summary>The scenarios that kill a worker holding the work they watch, so recovery must reclaim an attempt.</summary>
    public static bool RequiresReclaim(string id) =>
        id
            is "chaos"
                or "crash-after-checkpoint"
                or "crash-after-effect"
                or "crash-in-database-step"
                or "crash-after-database-step"
                or "at-most-once"
                or "parent-dies-during-fan-out"
                or "kill-busy-worker"
                or "kill-all-workers"
                or "mass-orphan"
                or "non-idempotent-sink"
                or "idempotent-sink-crash";

    public static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        int repetition,
        CancellationToken ct
    )
    {
        if (scenario.Id == "database-crash" && !environment.OwnsDatabaseProcess)
        {
            await using var crashDatabase = new OwnedProvider(
                environment.Provider,
                bundle.Resolve($"repro/state/{environment.Provider}-database-crash-owned-{repetition}")
            );
            await crashDatabase.ProvisionAsync(plan, useComposeServer: false, ct, environment.CapShare);
            var settings = await crashDatabase.CaptureSettingsAsync(ct);
            foreach (var (key, value) in crashDatabase.ServerSpecs)
            {
                settings[key] = value;
            }
            bundle.Write(
                $"histories/{environment.Provider}-database-crash-owned-{repetition}-settings.json",
                settings,
                VerifyJson.Default.DictionaryStringString
            );
            var result = await LedgerValidation.ApplyAsync(
                await RunAsync(plan, scenario, crashDatabase, bundle, repetition, ct),
                crashDatabase.TakeTrials(),
                bundle,
                ct
            );
            crashDatabase.RetainState = result.Status != "PASS";
            return result;
        }
        var tag = $"{environment.Provider}-{scenario.Id}-fault-{repetition}";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
        var jobs = host.Services.GetRequiredService<IJobs>();
        using var effects = new EffectService(bundle.Resolve($"repro/state/{tag}/effects.db"));
        await effects.StartAsync(ct);
        var input = scenario.Work[0].ToInput("root", 0, plan.Seed);
        if (input.EffectMode == "database")
        {
            await DomainEffects.CreateAsync(state, ct);
        }
        var sideInputs = scenario.Id is "kill-busy-worker" or "kill-all-workers" or "database-crash" or "rolling-restart"
            ? Enumerable.Range(0, 32).Select(i => new WorkInput($"side-{i}", WorkMs: 1000)).ToArray()
            : [];
        var expected = WorkloadModel.Expected(new[] { input }.Concat(sideInputs));
        if (scenario.Id == "at-most-once")
        {
            expected[0] = WorkloadModel.InterruptedCharge(expected[0]);
        }
        if (scenario.Id == "cancel-descendants")
        {
            expected = expected
                .Where(e => e.Parent is null || Enumerable.Range(0, 4).Any(i => e.Key == $"root/child-{i}"))
                .Select(e => e with { Status = "Cancelled", Result = null })
                .ToArray();
        }
        List<OwnedWorker> workers = [];
        List<Check> checks = [];
        FaultEvidence? fault = null;
        var transientReadRetries = 0;
        var bound = 0;
        var observingRecovery = false;
        try
        {
            var worker = OwnedWorker.Start(state, effects);
            workers.Add(worker);
            await worker.ReadyAsync(ct);
            bound = plan.Deadline(expected.Length, worker.Settings!.LeaseSeconds, environment.DrainRate);
            if (scenario.Id is "kill-busy-worker" or "kill-all-workers" or "rolling-restart")
            {
                var survivor = OwnedWorker.Start(state, effects);
                workers.Add(survivor);
                await survivor.ReadyAsync(ct);
            }
            var root = await jobs.EnqueueAsync(
                new EnqueueJobRequest("verify", "work", JobPayload.Json(input, WorkJson.Default.WorkInput), IdempotencyKey: input.Key),
                ct
            );
            foreach (var side in sideInputs)
            {
                await jobs.EnqueueAsync(
                    new EnqueueJobRequest("verify", "work", JobPayload.Json(side, WorkJson.Default.WorkInput), IdempotencyKey: side.Key),
                    ct
                );
            }
            var reader = new DurableReader(state);
            if (scenario.Id == "durable-timer")
            {
                await WaitAsync(
                    async () =>
                        (await jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(root, PageSize: 100), ct)).Items.Any(c =>
                            c.Name == "sleep" && c.DueAtUtc is not null
                        ),
                    bound,
                    ct
                );
                var armed = (await jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(root, PageSize: 100), ct)).Items.FirstOrDefault(
                    c => c.Name == "sleep"
                );
                var armedBeforeDue = armed?.DueAtUtc > DateTimeOffset.UtcNow;
                checks.Add(new("timer-armed", input.Key, armed?.DueAtUtc is not null, "Durable timer existed before restart."));
                var killed = worker.Kill();
                fault = new(
                    "durable-timer-worker-restart",
                    [input.Key],
                    armedBeforeDue,
                    killed,
                    false,
                    RecordedAtUtc: DateTimeOffset.UtcNow
                );
                var replacement = OwnedWorker.Start(state, effects);
                workers.Add(replacement);
                await replacement.ReadyAsync(ct);
                observingRecovery = true;
                await WaitAsync(async () => (await jobs.GetAsync(root, ct))?.Status.IsFinished == true, bound, ct);
                var timer = (await jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(root, PageSize: 100), ct)).Items.FirstOrDefault(
                    c => c.Name == "sleep"
                );
                checks.Add(
                    new(
                        "timer-not-early",
                        input.Key,
                        timer is not null && timer.ModifiedAtUtc >= timer.DueAtUtc,
                        "Timer consumption timestamp follows its persisted due instant."
                    )
                );
                checks.Add(
                    new(
                        "timer-due-kept",
                        input.Key,
                        armed?.DueAtUtc is not null && timer?.DueAtUtc == armed.DueAtUtc,
                        "The restart kept the due instant the timer was armed with instead of arming it again."
                    )
                );
                checks.Add(
                    new("timer-consumed", input.Key, timer?.Status == CheckpointStatus.Consumed, "The resumed handler consumed the timer.")
                );
            }
            else
            {
                var boundary = input.Boundary!;
                var pid = await effects.WaitBarrierAsync(boundary, TimeSpan.FromSeconds(bound), ct);
                worker = workers.FirstOrDefault(w => w.Id == pid) ?? worker;
                var inFlight = await jobs.GetAsync(root, ct);
                var reached = pid == worker.Id && inFlight?.Status == JobStatus.Executing;
                if (!reached)
                {
                    return CaseResult.Incomplete(
                        scenario.Id,
                        environment.Provider,
                        "fault",
                        "Required barrier was not observed on a durably in-flight root."
                    );
                }
                if (scenario.Id == "crash-after-checkpoint")
                {
                    var snapshot = await reader.OutcomesAsync(ct);
                    checks.Add(
                        new(
                            "checkpoint-before-kill",
                            input.Key,
                            snapshot.Single(r => r.Key == "root").Steps?.Contains("step-2=14", StringComparer.Ordinal) == true,
                            "Step 2 was independently visible before termination."
                        )
                    );
                }
                if (scenario.Id == "parent-dies-during-fan-out")
                {
                    var snapshot = await reader.ReadAsync(null, ct);
                    checks.Add(
                        new(
                            "partial-creation",
                            input.Key,
                            snapshot.Count(r => r.ParentJobId == root.JobId) == 4,
                            "Exactly four children existed at the injection boundary."
                        )
                    );
                }
                // Only the root is held at the barrier. A side job or child can finish while the kill lands.
                List<(int Kill, SampledAttempt Attempt)> others = [];
                if (scenario.Id is "kill-busy-worker" or "kill-all-workers" or "parent-dies-during-fan-out")
                {
                    foreach (var target in workers.Where(w => scenario.Id == "kill-all-workers" || w.Id == pid))
                    {
                        var held = await reader.RunningAttemptsAsync(target.Id, ct);
                        others.AddRange(held.Where(a => a.JobId != root.JobId).Select(a => (1, a)));
                    }
                }
                if (scenario.Id == "database-crash")
                {
                    await environment.RestartDatabaseAsync(ct);
                    await effects.ReleaseAsync(ct);
                }
                else
                {
                    if (scenario.Id == "rolling-restart")
                    {
                        await effects.ReleaseAsync(ct);
                        checks.Add(
                            new(
                                "graceful-worker-stop",
                                input.Key,
                                await worker.StopAsync(ct),
                                "Rolling restart acknowledged graceful process shutdown while another worker remained available."
                            )
                        );
                    }
                    else if (scenario.Id == "kill-all-workers")
                    {
                        foreach (var process in workers)
                        {
                            if (!process.Kill())
                            {
                                return CaseResult.Incomplete(
                                    scenario.Id,
                                    environment.Provider,
                                    "fault",
                                    "Owned worker termination was not acknowledged."
                                );
                            }
                        }
                    }
                    else
                    {
                        if (!worker.Kill())
                        {
                            return CaseResult.Incomplete(
                                scenario.Id,
                                environment.Provider,
                                "fault",
                                "Owned worker termination was not acknowledged."
                            );
                        }
                    }
                    if (scenario.Id == "cancel-descendants")
                    {
                        await jobs.CancelAsync(root, ct: ct);
                    }
                    if (scenario.Id != "kill-busy-worker")
                    {
                        for (var i = 0; i < (scenario.Id == "kill-all-workers" ? 2 : 1); i++)
                        {
                            var replacement = OwnedWorker.Start(state, effects);
                            workers.Add(replacement);
                            await replacement.ReadyAsync(ct);
                        }
                    }
                }
                fault = new(boundary, [input.Key], reached, true, false, RecordedAtUtc: DateTimeOffset.UtcNow);
                observingRecovery = true;
                await WaitAsync(async () => (await RecoveryReadAsync(() => jobs.GetAsync(root, ct)))?.Status.IsFinished == true, bound, ct);
                if (sideInputs.Length > 0)
                {
                    await plan.DrainAsync(() => RecoveryReadAsync(() => reader.UnfinishedRootsAsync(ct)), bound, ct);
                }
                bool reclaim;
                if (RequiresReclaim(scenario.Id))
                {
                    var rows = (await RecoveryReadAsync(() => reader.ReadAsync(null, ct))).ToDictionary(r => r.JobId);
                    var evidence = await RecoveryReadAsync(() => reader.AttemptEvidenceAsync(rows.Keys, ct));
                    rows.Remove(root.JobId, out var row);
                    var sample = new SampledAttempt(root.JobId, inFlight!.ExecutionNumber, inFlight.LeasedByWorkerId ?? 0);
                    var accounting = evidence.Account(sample, row, kill: 1, requireReclaim: true);
                    checks.Add(accounting);
                    reclaim = accounting.Passed;
                    evidence.Reconcile(others, rows, checks);
                    if (scenario.Id == "at-most-once" && row is not null)
                    {
                        checks.Add(evidence.InterruptedEffect(row));
                    }
                }
                else
                {
                    reclaim = (await RecoveryReadAsync(() => jobs.GetAsync(root, ct))) is { ExecutionNumber: > 1 };
                }
                fault = fault with { ReclaimObserved = reclaim };
                if (scenario.Id != "cancel-descendants")
                {
                    checks.Add(
                        new(
                            "observed-reclaim",
                            input.Key,
                            reclaim || scenario.Id is "database-crash" or "rolling-restart",
                            "The root ran again after the fault, which a database crash or a rolling restart need not cause."
                        )
                    );
                }
            }
            if (scenario.Id == "crash-after-checkpoint")
            {
                var events = await jobs.Ledger.ListEventsAsync(
                    new(JobNamespace: "verify", Job: root, EventCode: EventCode.JobNoteRecorded, PageSize: 100),
                    ct
                );
                foreach (var step in Enumerable.Range(1, input.Steps))
                {
                    checks.Add(
                        new(
                            "checkpoint-body-once",
                            $"step-{step}",
                            events.Items.Count(e => e.Message == $"checkpoint-body {step}") == 1,
                            "Committed checkpoint bodies are reused after recovery, independently witnessed by durable notes."
                        )
                    );
                }
            }
            var actual = await RecoveryReadAsync(() => reader.OutcomesAsync(ct));
            checks.AddRange(OutcomeCheck.Reconcile(expected, actual));
            var sink = await effects.CountsAsync(ct);
            if (input.EffectMode == "database")
            {
                var stored = await RecoveryReadAsync(() => DomainEffects.CountAsync(state, input.Key, ct));
                checks.Add(
                    new(
                        "database-effect-once",
                        input.Key,
                        stored == 1,
                        $"The step's own table holds {stored} row(s) for the job: the write commits with the step's record or not at all."
                    )
                );
            }
            else if (input.EffectMode is not null)
            {
                checks.Add(
                    new(
                        "external-effect-applications",
                        input.Key,
                        input.AtMostOnce || input.Boundary == "completion" ? sink.Requests == 1 && sink.Applications == 1
                            : input.EffectMode == "idempotent" ? sink.Requests >= 2 && sink.Applications == 1
                            : sink.Requests >= 2 && sink.Applications == sink.Requests,
                        $"Independent sink: {sink.Requests} requests, {sink.Applications} applications. Idempotency belongs to the sink."
                    )
                );
            }
            bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
            fault = fault! with
            {
                Provider = environment.Provider,
                CaseId = scenario.Id,
                Repetition = repetition,
                RecordedAtUtc = fault.RecordedAtUtc ?? DateTimeOffset.UtcNow,
            };
            bundle.Write($"histories/{tag}-fault.json", fault, VerifyJson.Default.FaultEvidence);
            bundle.Append("faults.jsonl", fault!, VerifyJson.Default.FaultEvidence);
            var covered = OutcomeCheck.FaultCovered(fault!, requireReclaim: RequiresReclaim(scenario.Id));
            var passed = checks.Where(c => c.Code != "observed-reclaim").All(c => c.Passed);
            return new(
                scenario.Id,
                environment.Provider,
                "fault",
                repetition,
                !passed ? "FAIL"
                    : covered ? "PASS"
                    : "INCONCLUSIVE",
                !passed ? "Fault outcome check failed; exact evidence retained."
                    : covered
                        ? scenario.Id == "database-crash"
                                ? "Controller probes retry transient post-crash reads; the worker process is not restarted by the harness."
                            : null
                    : "Required injection/reclaim condition was not established.",
                passed ? "PASS" : "FAIL",
                passed ? "PASS" : "UNVERIFIED",
                covered ? "COMPLETE" : "INCOMPLETE",
                "NOT_MEASURED",
                new()
                {
                    ["external_requests"] = new(sink.Requests, "requests"),
                    ["external_applications"] = new(sink.Applications, "applications"),
                    ["controller_recovery_read_retries"] = new(transientReadRetries, "retries"),
                },
                [
                    $"histories/{tag}-checks.json",
                    $"histories/{tag}-fault.json",
                    .. bundle.WriteRows(tag, passed && covered, expected, actual),
                ],
                Instrumented: true
            );
        }
        catch (TimeoutException) when (observingRecovery && fault is { BoundaryObserved: true, InjectionAcknowledged: true })
        {
            var observer = new DurableReader(state);
            ObservedOutcome[] actual;
            try
            {
                actual = await observer.OutcomesAsync(ct);
            }
            catch (DbException)
            {
                return CaseResult.Incomplete(
                    scenario.Id,
                    environment.Provider,
                    "fault",
                    "The injected fault was acknowledged, but the controller could not reconcile durable state within the recovery bound."
                );
            }
            var reconciliation = OutcomeCheck.Reconcile(expected, actual);
            var unresolved = actual
                .Where(o => o.Status is not ("Succeeded" or "Failed" or "Cancelled"))
                .Select(o => o.Key.Split('/')[0])
                .ToHashSet(StringComparer.Ordinal);
            var acknowledged = expected.Where(o => o.Parent is null).Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
            var safety =
                OutcomeCheck.SafetyFailures(reconciliation, unresolved, acknowledged.Contains).Length > 0 ? "FAIL"
                : unresolved.Count > 0 ? "UNVERIFIED"
                : "PASS";
            checks.AddRange(reconciliation);
            checks.Add(
                new(
                    "recovery-liveness",
                    input.Key,
                    false,
                    $"Acknowledged work did not reach its required observed outcome within {bound} seconds after the recovery observation began."
                )
            );
            fault = fault with { Provider = environment.Provider, CaseId = scenario.Id, Repetition = repetition };
            bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
            var rows = bundle.WriteRows(tag, false, expected, actual);
            bundle.Write($"histories/{tag}-fault.json", fault, VerifyJson.Default.FaultEvidence);
            bundle.Append("faults.jsonl", fault, VerifyJson.Default.FaultEvidence);
            return new(
                scenario.Id,
                environment.Provider,
                "fault",
                repetition,
                "FAIL",
                "Observed recovery exceeded its declared liveness bound; exact unresolved identities are retained.",
                safety,
                "FAIL",
                "INCOMPLETE",
                "NOT_MEASURED",
                new() { ["recovery_bound"] = new(bound, "seconds") },
                [$"histories/{tag}-checks.json", $"histories/{tag}-fault.json", .. rows],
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

        async Task<T> RecoveryReadAsync<T>(Func<Task<T>> query)
        {
            var deadline = Stopwatch.GetTimestamp() + bound * Stopwatch.Frequency;
            while (true)
            {
                try
                {
                    return await query();
                }
                catch (DbException ex) when (scenario.Id == "database-crash" && ex.IsTransient && Stopwatch.GetTimestamp() < deadline)
                {
                    transientReadRetries++;
                    await Task.Delay(100, ct);
                }
            }
        }
    }

    /// <summary>
    /// Waits for <paramref name="condition"/> with a fixed bound; a wait on a set of jobs completing is
    /// <see cref="RunPlan.DrainAsync"/>.
    /// </summary>
    internal static async Task WaitAsync(Func<Task<bool>> condition, int seconds, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed.TotalSeconds > seconds)
            {
                throw new TimeoutException("Declared recovery bound elapsed.");
            }
            await Task.Delay(25, ct);
        }
    }
}

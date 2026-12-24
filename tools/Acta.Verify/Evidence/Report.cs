using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Acta.Verify;

/// <summary>
/// The run report, answers first: the verdict per database, the claim a release may quote, each measured scenario's
/// rates, the correctness grid, what did not pass, and how the run was made. report.html renders the same Markdown,
/// and <see cref="SitePage"/> renders it as a page of the site.
/// </summary>
public static partial class Report
{
    public static string Markdown(string directory, RunResult result) => Write(directory, result, full: true, []);

    /// <summary>
    /// The report of a run published with its reruns. Each of <paramref name="reruns"/> ran the whole suite again on some of
    /// the run's databases, and its cases stand for the run's there.
    /// </summary>
    public static string Markdown(string directory, RunResult result, IReadOnlyList<RunResult> reruns) =>
        Write(directory, result, full: true, reruns);

    /// <summary>The verdict, the verdict table and the claim lines; the console prints it at the end of a run.</summary>
    public static string Lead(string directory, RunResult result) => Write(directory, result, full: false, []);

    private static string Write(string directory, RunResult result, bool full, IReadOnlyList<RunResult> reruns)
    {
        ArgumentNullException.ThrowIfNull(result);
        var plan = Read(directory, "resolved-plan.json", VerifyJson.Default.RunPlan)
            ?? throw new InvalidDataException("The bundle has no readable plan.");
        var environment = Read(directory, "environment.json", VerifyJson.Default.DictionaryStringString) ?? [];
        var providers = Protocol.KnownProviders.Where(plan.Providers.Contains).ToArray();
        // A database run again whole stands for the run there: the latest such rerun's cases replace the run's.
        var again = new Dictionary<string, RunResult>(StringComparer.Ordinal);
        foreach (var rerun in reruns)
        {
            foreach (var provider in rerun.Scope.RequestedProviders.Where(providers.Contains))
            {
                again[provider] = rerun;
            }
        }
        if (again.Count > 0)
        {
            CaseResult[] merged =
            [
                .. result.Cases.Where(c => !again.ContainsKey(c.Provider)),
                .. again.SelectMany(a => a.Value.Cases.Where(c => c.Provider == a.Key)),
            ];
            var harnessError = result.HarnessError || again.Values.Any(r => r.HarnessError);
            var status = Verdicts.Overall(
                merged,
                result.Status == "ABORTED" || again.Values.Any(r => r.Status == "ABORTED"),
                result.Durability.SettingsVerified && again.Values.All(r => r.Durability.SettingsVerified)
            );
            // The merged cases pass only where a run's own would: no harness error, and the plan's whole scope answered.
            result = result with
            {
                Cases = merged,
                HarnessError = harnessError,
                Status = status == "PASS" && (harnessError || BundleVerifier.Incomplete(plan, merged)) ? "INCONCLUSIVE" : status,
            };
        }
        var cases = result.Cases.Where(c => c.Provider != "harness").ToArray();
        var settled = again.Count > 0 && result.Status == "PASS";
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# Acta Verify: {(settled ? "PASS after reruns" : Word(result.Status))}\n\n");
        text.Append(
            CultureInfo.InvariantCulture,
            $"{Opening(plan, result, environment, providers)}{string.Concat(again.Select(a => FromRerun(result, a.Key, a.Value)))}\n\n"
        );
        VerdictTable(text, plan, cases, providers);
        foreach (var claim in Claims(plan, cases, providers, environment))
        {
            text.Append(CultureInfo.InvariantCulture, $"> {claim}\n\n");
        }
        if (!full)
        {
            return text.ToString();
        }
        var measured = plan.Scenarios.Where(s => ScenarioRunner.PhaseOf(s) == "performance").ToArray();
        if (measured.Length > 0)
        {
            text.Append("## Performance\n\n");
            text.Append(
                "Speed is a number of the machine the run names and decides no verdict. Every job of every trial below was still reconciled, one by one, whether its rate held or not.\n\n"
            );
            DrainTable(text, measured, cases, providers);
            foreach (var scenario in measured)
            {
                Performance(text, plan, scenario, cases, providers);
            }
        }
        Correctness(text, plan, cases, providers);
        NotPassing(text, plan, result);
        Made(text, directory, plan, result, environment, [.. providers.Where(p => !again.ContainsKey(p))]);
        if (again.Count > 0)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"\n{string.Concat(again.Select(a => $"- {Name(a.Key)}'s rerun: `{a.Value.RunId}`.\n"))}\n"
            );
        }
        return text.ToString();
    }

    /// <summary>Where a database's results come from when a rerun of the whole suite stands for the run there.</summary>
    private static string FromRerun(RunResult run, string provider, RunResult rerun)
    {
        var commit = rerun.Provenance.SourceCommit;
        return $" {Name(provider)}'s results are from its rerun, started {Started(rerun.RunId)}"
            + (
                commit == run.Provenance.SourceCommit
                    ? "."
                    : $", on commit `{commit[..Math.Min(9, commit.Length)]}`, which changes only Verify and the tests."
            );
    }

    private static string Opening(RunPlan plan, RunResult result, Dictionary<string, string> environment, string[] providers)
    {
        var commit = result.Provenance.SourceCommit;
        var started = Started(plan.RunId);
        var wall = double.TryParse(environment.GetValueOrDefault("run_wall_seconds"), CultureInfo.InvariantCulture, out var seconds)
            ? $", {Duration(seconds)}"
            : "";
        return $"The {plan.SuiteName} suite on {string.Join(", ", providers.Select(Name))}, commit `{commit[..Math.Min(9, commit.Length)]}`"
            + (result.Provenance.SourceDirty ? " with uncommitted changes" : "")
            + $", started {started}{wall}, on {environment.GetValueOrDefault("cpu_model", "an unrecorded machine")}.";
    }

    /// <summary>When a run started, read from its id.</summary>
    private static string Started(string runId) =>
        DateTime.TryParseExact(
            runId.Split('-')[0],
            "yyyyMMdd'T'HHmmssfff'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var start
        )
            ? start.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
            : "an unrecorded time";

    private static void VerdictTable(StringBuilder text, RunPlan plan, CaseResult[] cases, string[] providers)
    {
        text.Append(
            CultureInfo.InvariantCulture,
            $"| | {string.Join(" | ", providers.Select(Name))} |\n|---|{string.Concat(providers.Select(_ => "---|"))}\n"
        );
        void Row(string label, Func<string, string> cell) =>
            text.Append(CultureInfo.InvariantCulture, $"| {label} | {string.Join(" | ", providers.Select(p => Cell(cell(p))))} |\n");
        var correctness = plan
            .Scenarios.Where(s => s.Group is "correctness" or "faults")
            .Select(s => s.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (correctness.Count > 0)
        {
            Row("Correctness", p => Grade(cases.Where(c => c.Provider == p && correctness.Contains(c.Id)), "scenario"));
        }
        if (plan.Scenarios.FirstOrDefault(s => s.Runner == "chaos") is { } chaosScenario)
        {
            Row("Crash-recovery chaos", p =>
                cases.Where(c => c.Provider == p && c.Id == chaosScenario.Id && c.Phase != "reconcile").ToArray() is { Length: > 0 } chaos
                    ? Grade(chaos, "trial")
                        + (
                            chaos[0].Status == "PASS"
                                ? $", {Number(Value(chaos[0], "acknowledged_roots"))} jobs, {Number(Value(chaos[0], "kills_with_reclaim"))} busy kills reclaimed"
                                : ""
                        )
                    : "not run"
            );
        }
        Row("Ledger checks", p =>
        {
            var checkedTrials = cases
                .Where(c => c.Provider == p)
                .Sum(c => c.Evidence.Count(e => e.EndsWith("-ledger.json", StringComparison.Ordinal)));
            var violated = cases.Count(c =>
                c.Provider == p && c.Reason?.StartsWith("Ledger checks returned", StringComparison.Ordinal) == true
            );
            return violated > 0 ? $"fail, {violated} trials violated"
                : checkedTrials > 0 ? $"pass, {checkedTrials:N0} trials checked"
                : "not run";
        });
        var measured = plan.Scenarios.Where(s => ScenarioRunner.PhaseOf(s) == "performance").ToArray();
        foreach (var scenario in measured.Where(s => s.Headline is not null))
        {
            Row(scenario.Headline!, p => Headline(scenario, cases, p));
        }
        text.Append('\n');
    }

    /// <summary>A scenario's result on a database in words: a ladder's confirmed or highest held rate, a drain's steady rate.</summary>
    private static string Headline(Scenario scenario, CaseResult[] cases, string provider)
    {
        if (ScenarioRunner.Unwritten(scenario, provider) is not null)
        {
            return "not written";
        }
        var trials = cases.Where(c => c.Provider == provider && c.Id == scenario.Id).ToArray();
        if (scenario.Runner == "drain")
        {
            return Median(trials.Where(t => t.Phase == "measure" && Verdicts.RateOutcome(t) == "held"), "db_steady_drain_rate") is { } drain
                ? $"{Number(drain)} jobs/s"
                : "no drain qualified";
        }
        return trials.Length == 0 ? "not run"
            : Confirmed(trials) is { } confirmed ? $"{Number(Sustained(confirmed))} jobs/s"
            : Highest(trials) is { } held ? $"held {Number(held)}/s offered"
            : trials.Any(t => Verdicts.RateOutcome(t) == "failed") ? "failed"
            : "held no rate";
    }

    /// <summary>The confirmation that held.</summary>
    private static CaseResult? Confirmed(IEnumerable<CaseResult> trials) =>
        trials.FirstOrDefault(t => t.Phase == "confirm" && Verdicts.RateOutcome(t) == "held");

    /// <summary>The jobs a second a held trial completed, never above what it was offered: a window also completes what its warmup left.</summary>
    private static double? Sustained(CaseResult trial) =>
        Value(trial, "window_completed_rate") is { } completed && Value(trial, "offered_rate") is { } offered
            ? Math.Min(completed, offered)
            : null;

    /// <summary>The highest rate a ladder held, or null when it held none.</summary>
    private static double? Highest(IEnumerable<CaseResult> trials) =>
        trials.Where(t => t.Phase == "measure" && Verdicts.RateOutcome(t) == "held").Max(t => Value(t, "offered_rate"));

    /// <summary>The claim a release may quote, one per headline ladder confirmed on a database.</summary>
    private static IEnumerable<string> Claims(RunPlan plan, CaseResult[] cases, string[] providers, Dictionary<string, string> environment)
    {
        foreach (var scenario in plan.Scenarios.Where(s => s.Headline is not null && s.Runner == "rate-ladder"))
        {
            foreach (var provider in providers)
            {
                var trials = cases.Where(c => c.Provider == provider && c.Id == scenario.Id).ToArray();
                if (Confirmed(trials) is not { } confirmed)
                {
                    continue;
                }
                var workers = scenario.Workers[provider];
                var how = Wake(scenario, provider);
                var wake = how == "by polling" ? " polling for work" : $", woken {how}";
                yield return $"**{Number(Sustained(confirmed))} fully executed, durably completed jobs per second** on {Name(provider)}: "
                    + $"{workers} worker{(workers == 1 ? "" : "s")}{wake}, "
                    + $"{(scenario.JobsPerCall == 1 ? "one job" : $"{scenario.JobsPerCall} jobs")} per enqueue call, "
                    + $"up to {Number(ScenarioRunner.Calls(plan, scenario, provider))} calls in flight, "
                    + $"held {plan.Suite.ConfirmSeconds} s at {Number(Value(confirmed, "offered_rate"))}/s offered, "
                    + $"p99 {Milliseconds(Value(confirmed, "primary_latency_p99"))}, {environment.GetValueOrDefault("cpu_model", "this machine")}.";
            }
        }
    }

    /// <summary>
    /// The drains side by side, a table for each database: a row for each count of namespaces, a column for each count of
    /// workers. A database whose drains all run on one topology gets none.
    /// </summary>
    private static void DrainTable(StringBuilder text, Scenario[] measured, CaseResult[] cases, string[] providers)
    {
        var tables = providers
            .Select(p =>
                (
                    Provider: p,
                    Drains: measured
                        .Where(s => s.Runner == "drain" && !s.SettingIsTrue("hold_snapshot", p) && ScenarioRunner.Unwritten(s, p) is null)
                        .ToLookup(s => (Namespaces: s.Namespaces[p], Workers: s.Workers[p]))
                )
            )
            .Where(t => t.Drains.Count > 1)
            .ToArray();
        if (tables.Length == 0)
        {
            return;
        }
        text.Append("### Drain by namespaces and workers\n\nThe steady rate of every drain below, by the topology it ran on.\n\n");
        foreach (var (provider, drains) in tables)
        {
            var workers = drains.Select(d => d.Key.Workers).Distinct().Order().ToArray();
            text.Append(
                CultureInfo.InvariantCulture,
                $"| {Name(provider)} | {string.Join(" | ", workers.Select(w => Counted(w, "worker")))} |\n|---|{string.Concat(workers.Select(_ => "---:|"))}\n"
            );
            foreach (var namespaces in drains.Select(d => d.Key.Namespaces).Distinct().Order())
            {
                var cells = workers.Select(w => string.Join(", ", drains[(namespaces, w)].Select(s => Headline(s, cases, provider))));
                text.Append(CultureInfo.InvariantCulture, $"| {Counted(namespaces, "namespace")} | {string.Join(" | ", cells)} |\n");
            }
            text.Append('\n');
        }

        static string Counted(int count, string noun) => $"{Number(count)} {noun}{(count == 1 ? "" : "s")}";
    }

    private static void Performance(StringBuilder text, RunPlan plan, Scenario scenario, CaseResult[] cases, string[] providers)
    {
        text.Append(CultureInfo.InvariantCulture, $"### {scenario.Title}\n\n{scenario.Question}\n\n{Setup(plan, scenario, providers)}\n\n");
        if (scenario.Runner == "competitive-parity")
        {
            text.Append(
                "Informational single-engine profile (Result indicates clean completion and drain, not a speed). The completion write is stamped as its transaction begins, so its commit lands up to one write later.\n\n"
                    + "| Database | Sub-benchmark | Throughput | Start p50 / p99 | Return p50 / p99 | Completion write p50 / p99 | Live / Alloc DB | Result |\n|---|---|---:|---:|---:|---:|---:|---|\n"
            );
            foreach (var provider in providers)
            {
                if (ScenarioRunner.Unwritten(scenario, provider) is { } reason)
                {
                    text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | | | {Cell(reason)} |\n");
                    continue;
                }
                foreach (var expectedPhase in CompetitiveParityCase.ExpectedPhases(scenario, provider))
                {
                    var trial = cases.FirstOrDefault(c => c.Provider == provider && c.Id == scenario.Id && c.Phase == expectedPhase);
                    if (trial is null)
                    {
                        text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | {expectedPhase} | | | | | | not run |\n");
                        continue;
                    }
                    var rateText = Value(trial, "primary_rate") is { } r ? $"{Number(r)} jobs/s" : "-";
                    var startText = PairMs(trial, "start_latency_p50", "start_latency_p99");
                    var returnText = PairMs(trial, "handler_return_latency_p50", "handler_return_latency_p99");
                    var writeText = PairMs(trial, "completion_write_latency_p50", "completion_write_latency_p99");
                    var dbText =
                        Value(trial, "database_live_storage") is { } live && Value(trial, "database_allocated_storage") is { } alloc
                            ? string.Create(CultureInfo.InvariantCulture, $"{live / 1048576.0:F1} / {alloc / 1048576.0:F1} MB")
                            : "-";
                    text.Append(
                        CultureInfo.InvariantCulture,
                        $"| {Name(provider)} | {expectedPhase} | {rateText} | {startText} | {returnText} | {writeText} | {dbText} | {Cell(trial.Status)} |\n"
                    );
                }
            }
            text.Append('\n');
            return;

            static string PairMs(CaseResult trial, string p50Key, string p99Key) =>
                Value(trial, p50Key) is { } p50 && Value(trial, p99Key) is { } p99 ? $"{Milliseconds(p50)} / {Milliseconds(p99)}" : "-";
        }
        if (scenario.Runner == "drain")
        {
            text.Append(
                "| Database | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |\n|---|---:|---:|---:|---:|---|\n"
            );
            foreach (var provider in providers)
            {
                if (ScenarioRunner.Unwritten(scenario, provider) is { } reason)
                {
                    text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | {Cell(reason)} |\n");
                    continue;
                }
                foreach (var trial in cases.Where(c => c.Provider == provider && c.Id == scenario.Id && c.Phase == "measure"))
                {
                    text.Append(
                        CultureInfo.InvariantCulture,
                        $"| {Name(provider)} | {Number(Value(trial, "intended_roots"))} | {Number(Value(trial, "db_steady_drain_rate"))} jobs/s | {Number(Value(trial, "db_drain_seconds"))} s | {Disk(trial)} | {Cell(Outcome(plan, scenario, trial))} |\n"
                    );
                }
            }
            text.Append('\n');
            return;
        }
        text.Append(
            "| Database | Offered/s | Window | Completed/s | p99 | Disk write, mean / p95 | Result |\n|---|---:|---:|---:|---:|---:|---|\n"
        );
        foreach (var provider in providers)
        {
            if (ScenarioRunner.Unwritten(scenario, provider) is { } reason)
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | | {Cell(reason)} |\n");
                continue;
            }
            var trials = cases
                .Where(c => c.Provider == provider && c.Id == scenario.Id && c.Phase is "capacity" or "measure" or "confirm")
                .ToArray();
            if (trials.Length == 0)
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | | not run |\n");
            }
            foreach (var trial in trials)
            {
                // An overload trial offers its overload rate first and the quiet rate after it.
                var offered = Number(Value(trial, "offered_rate"));
                text.Append(
                    CultureInfo.InvariantCulture,
                    $"| {Name(provider)} | {(Value(trial, "overload_rate") is { } overload ? $"{Number(overload)}, then {offered}" : offered)} | {Number(Value(trial, "scheduled_window_seconds"))} s | {Number(Value(trial, "window_completed_rate"))} | {Milliseconds(Value(trial, "primary_latency_p99"))} | {Disk(trial)} | {Cell(Outcome(plan, scenario, trial))} |\n"
                );
            }
        }
        text.Append('\n');
        if (
            scenario.Runner == "rate-ladder"
            && providers.Where(p => ScenarioRunner.Unwritten(scenario, p) is null).ToArray() is { Length: > 0 } ran
        )
        {
            var found = ran.Select(p => $"{Name(p)} {Headline(scenario, cases, p)}");
            text.Append(CultureInfo.InvariantCulture, $"Result: {string.Join("; ", found)}.\n\n");
        }
        StorageTable(text, cases.Where(c => c.Id == scenario.Id && c.Metrics.ContainsKey("storage_limit")).ToArray());
    }

    /// <summary>The figure each trial of a scenario with a storage limit is judged by, or nothing when it has no such trial.</summary>
    private static void StorageTable(StringBuilder text, CaseResult[] trials)
    {
        if (trials.Length == 0)
        {
            return;
        }
        text.Append(
            "Storage, read before the first arrival and at the drain's end. A trial that held its rate fails when the growth is over the limit or was not read.\n\n"
                + "| Database | Offered/s | Figure | Start | End | Growth | Limit | WAL bytes per job |\n|---|---:|---|---:|---:|---:|---:|---:|\n"
        );
        foreach (var trial in trials)
        {
            string Figure(string name) => trial.Metrics.GetValueOrDefault(name) is { } metric ? StorageGrowth.Text(metric) : "-";
            text.Append(
                CultureInfo.InvariantCulture,
                $"| {Name(trial.Provider)} | {Number(Value(trial, "offered_rate"))} | {StorageGrowth.Figure(trial.Provider).Name} | {Figure("storage_start")} | {Figure("storage_end")} | {Figure("storage_growth")} | {Figure("storage_limit")} | {Figure("database_wal_bytes_per_root")} |\n"
            );
        }
        text.Append('\n');
    }

    /// <summary>The topology a scenario runs, per database where it differs.</summary>
    private static string Setup(RunPlan plan, Scenario scenario, string[] providers)
    {
        string PerDatabase(Func<string, int> value) =>
            providers.Select(value).Distinct().Count() == 1
                ? Number(value(providers[0]))
                : string.Join(", ", providers.Select(p => $"{Number(value(p))} on {Name(p)}"));
        List<string> parts =
        [
            $"workers: {PerDatabase(p => scenario.Workers.GetValueOrDefault(p, 1))}",
            $"namespaces: {PerDatabase(p => scenario.Namespaces.GetValueOrDefault(p, 1))}",
            $"executors per worker: {(scenario.Executors is { } executors ? Number(executors) : "the product default")}",
        ];
        if (scenario.Runner != "competitive-parity")
        {
            parts.Add($"enqueue calls in flight: {PerDatabase(p => ScenarioRunner.Calls(plan, scenario, p))}");
            parts.Add($"jobs per call: {Number(scenario.JobsPerCall)}");
        }
        if (scenario.Runner == "rate-ladder")
        {
            var wakes = providers.Select(p => Wake(scenario, p)).Distinct().ToArray();
            parts.Add(
                $"workers learn of new work: {(wakes.Length == 1 ? wakes[0] : string.Join(", ", providers.Select(p => $"{Wake(scenario, p)} on {Name(p)}")))}"
            );
        }
        if (scenario.Runner is not ("drain" or "competitive-parity"))
        {
            parts.Add($"p99 target: {Milliseconds(P99Target(plan, scenario))}");
        }
        return "Setup: " + string.Join("; ", parts) + ".";
    }

    /// <summary>How a rate-ladder scenario's workers learn of new work on <paramref name="provider"/>.</summary>
    private static string Wake(Scenario scenario, string provider) =>
        LoadTrial.RunsWorkerInProcess(
            scenario.AdmissionOnly ? LoadMode.Admission : LoadMode.Stream,
            scenario.Workers.GetValueOrDefault(provider, 1),
            scenario.Namespaces.GetValueOrDefault(provider, 1),
            scenario.CrossNamespace
        )
            ? "in process"
            : "by polling";

    private static double P99Target(RunPlan plan, Scenario scenario) => scenario.P99Ms ?? plan.Policy("measurement", "default_p99_ms");

    /// <summary>
    /// What a measured trial says about its rate, with what ended a miss in plain words, and the deadlocks the database
    /// detected meanwhile, when there were any.
    /// </summary>
    private static string Outcome(RunPlan plan, Scenario scenario, CaseResult trial)
    {
        var deadlocks = Value(trial, "deadlocks") is > 0 and var count ? $"; {Number(count)} deadlocks" : "";
        // An overload runs past its p99 target by design; its verdict is whether the backlog grew and everything completed.
        if (scenario.Runner == "overload" && trial.Phase == "measure")
        {
            return (
                    trial.Status == "PASS" && trial.Reason is null
                        ? $"pass: the backlog grew, then fell back in {Number(Value(trial, "recovery_seconds"))} s"
                        : $"{Word(trial.Status).ToLowerInvariant()}: {trial.Reason}"
                ) + deadlocks;
        }
        var outcome = Verdicts.RateOutcome(trial);
        return outcome switch
            {
                "held" => "held",
                "failed" => $"failed: {trial.Reason}",
                _ => $"{outcome}: {Why(plan, scenario, trial)}",
            } + deadlocks;
    }

    /// <summary>What ended a rate that did not hold, against the limit it crossed.</summary>
    private static string Why(RunPlan plan, Scenario scenario, CaseResult trial)
    {
        List<string> why = [];
        if (Value(trial, "refused_arrivals") is > 0 and var refused)
        {
            why.Add($"{Number(refused)} enqueues ended without a reply or a row");
        }
        if (Value(trial, "generator_late_arrivals") is > 0 and var late)
        {
            why.Add($"{Number(late)} arrivals picked up late by the harness");
        }
        if (Value(trial, "backlog_slope") is { } slope && Value(trial, "backlog_slope_tolerance") is { } tolerance && slope > tolerance)
        {
            why.Add($"backlog grew {Number(slope)} jobs/s, {Number(tolerance)} allowed");
        }
        if (Value(trial, "primary_latency_p99") is { } p99 && trial.Measurement == "UNSTABLE" && why.Count == 0)
        {
            why.Add($"p99 {Milliseconds(p99)} against a {Milliseconds(P99Target(plan, scenario))} target");
        }
        if (why.Count == 0)
        {
            why.Add(trial.Reason ?? trial.Measurement.ToLowerInvariant().Replace('_', ' '));
        }
        return string.Join(", ", why);
    }

    private static void Correctness(StringBuilder text, RunPlan plan, CaseResult[] cases, string[] providers)
    {
        foreach (var group in plan.Scenarios.Where(s => ScenarioRunner.PhaseOf(s) != "performance").GroupBy(s => s.Group))
        {
            var heading =
                group.Key == "faults" ? "Faults"
                : group.Key == "chaos" ? "Chaos"
                : "Correctness";
            text.Append(
                CultureInfo.InvariantCulture,
                $"## {heading}\n\n| Scenario | {string.Join(" | ", providers.Select(Name))} |\n|---|{string.Concat(providers.Select(_ => "---|"))}\n"
            );
            foreach (var scenario in group)
            {
                var cells = providers.Select(p =>
                    ScenarioRunner.Unwritten(scenario, p) is not null
                        ? "skipped"
                        : Grade(cases.Where(c => c.Provider == p && c.Id == scenario.Id), "trial")
                );
                text.Append(CultureInfo.InvariantCulture, $"| {Cell(scenario.Title)} | {string.Join(" | ", cells)} |\n");
            }
            text.Append('\n');
        }
    }

    private static void NotPassing(StringBuilder text, RunPlan plan, RunResult result)
    {
        var failing = result.Cases.Where(c => c.Status is not ("PASS" or "NOT_APPLICABLE")).ToArray();
        if (failing.Length == 0)
        {
            return;
        }
        text.Append("## What did not pass\n\n");
        // A scenario's closing coverage check is left out where the scenario's own trial did not pass: it only repeats the cause.
        foreach (
            var c in failing.Where(c =>
                c.Phase != "reconcile" || !failing.Any(o => o.Id == c.Id && o.Provider == c.Provider && o.Phase != "reconcile")
            )
        )
        {
            var scenario = plan.Scenarios.FirstOrDefault(s => s.Id == c.Id);
            var where = c.Provider == "harness" ? "the harness" : Name(c.Provider);
            var reason = c.Reason ?? "no reason recorded";
            var file = c.Evidence.FirstOrDefault(e => e.StartsWith("histories/", StringComparison.Ordinal));
            text.Append(
                CultureInfo.InvariantCulture,
                $"- **{scenario?.Title ?? c.Id}** on {where}, {Word(c.Status).ToLowerInvariant()}: {reason}{(file is null ? "" : $" (`{file}`)")}\n"
            );
        }
        text.Append('\n');
    }

    /// <summary>
    /// How the run was made. Its containers, connections, disk and wall time are told for <paramref name="providers"/>
    /// only: the databases whose results are the bundle's own, not a rerun's.
    /// </summary>
    private static void Made(
        StringBuilder text,
        string directory,
        RunPlan plan,
        RunResult result,
        Dictionary<string, string> environment,
        string[] providers
    )
    {
        var command =
            (
                plan.RunsWholeSuite
                    ? $"acta-verify {plan.SuiteName}"
                    : $"acta-verify run {string.Join(' ', plan.Scenarios.Select(s => s.Id))} --suite {plan.SuiteName}"
            )
            + $" --db {(plan.Providers.SequenceEqual(Protocol.AllProviders) ? "all" : string.Join(",", plan.Providers))}"
            + (plan.Seed == 1729 ? "" : $" --seed {plan.Seed}")
            + (plan.UseComposeServers ? " --use-compose-servers" : "");
        text.Append("## How this run was made\n\n");
        text.Append(
            CultureInfo.InvariantCulture,
            $"- Command: `{command}`{(plan.UseExternalServer ? ", with `ACTA_VERIFY_PG` set" : "")}.\n"
        );
        text.Append(
            CultureInfo.InvariantCulture,
            $"- Commit `{result.Provenance.SourceCommit}`{(result.Provenance.SourceDirty ? " with uncommitted changes" : "")}, measurement version {plan.MeasurementVersion}, written standard `{plan.ProtocolSha256[..12]}`.\n"
        );
        text.Append(
            CultureInfo.InvariantCulture,
            $"- Machine: {environment.GetValueOrDefault("cpu_model", "unrecorded")}, {environment.GetValueOrDefault("physical_cores", "?")} cores, {environment.GetValueOrDefault("processor_count", "?")} logical processors, {environment.GetValueOrDefault("os", "")}, {environment.GetValueOrDefault("runtime", "")}.\n"
        );
        if (
            environment.TryGetValue("docker_vm_memory_bytes", out var vm)
            && long.TryParse(vm, CultureInfo.InvariantCulture, out var vmBytes)
        )
        {
            var containers = providers
                .Where(p => environment.ContainsKey($"{p}_container_memory_mb"))
                .Select(p =>
                    environment.TryGetValue($"{p}_cluster_nodes", out var nodes)
                        ? $"{Name(p)} {nodes} x {environment[$"{p}_container_memory_mb"]} MB"
                        : $"{Name(p)} {environment[$"{p}_container_memory_mb"]} MB"
                );
            text.Append(
                CultureInfo.InvariantCulture,
                $"- Docker VM: {environment.GetValueOrDefault("docker_vm_cpus", "?")} CPUs, {vmBytes / 1073741824.0:F1} GB; measured containers capped at {string.Join(", ", containers)}.\n"
            );
        }
        foreach (var provider in providers)
        {
            // A phase other than performance records its servers under its own name, so the key is matched by its end.
            string? Spec(string name) =>
                environment.FirstOrDefault(e => e.Key.EndsWith($"{provider}_server_{name}", StringComparison.Ordinal)).Value;
            if (Spec("host") is { } host)
            {
                text.Append(
                    CultureInfo.InvariantCulture,
                    $"- {Name(provider)} ran on an external server, {Spec("description") ?? host}: its settings were read, not set, and the run never stopped it.\n"
                );
            }
        }
        foreach (var provider in providers)
        {
            var peak = result
                .Cases.Where(c => c.Provider == provider)
                .Select(c => Value(c, "database_peak_connections"))
                .OfType<double>()
                .DefaultIfEmpty()
                .Max();
            text.Append(CultureInfo.InvariantCulture, $"- {Name(provider)}: peak {Number(peak)} database connections.\n");
        }
        var units = providers
            .SelectMany(p => ScenarioRunner.Phases.Select(phase => (Phase: phase, Provider: p)))
            .Select(u =>
                (
                    u.Phase,
                    u.Provider,
                    Marker: Read(
                        directory,
                        RunResume.MarkerPath(RunResume.Unit(u.Phase, u.Provider)),
                        VerifyJson.Default.DictionaryStringString
                    )
                )
            )
            .Where(u => u.Marker is not null)
            .ToArray();
        if (units.Length > 0)
        {
            var walls = units.Select(u =>
                $"{u.Phase} on {Name(u.Provider)} {Duration(double.Parse(u.Marker!["wall_seconds"], CultureInfo.InvariantCulture))}"
            );
            text.Append(
                CultureInfo.InvariantCulture,
                $"- Wall time: {string.Join(", ", walls)}; correctness runs on every database at once, chaos one server at a time with SQLite beside them.\n"
            );
        }
        text.Append(
            CultureInfo.InvariantCulture,
            $"- Evidence: {EvidenceBundle.Bytes(directory) / 1048576.0:F1} MB of a {Number(plan.Policy("output", "passing_bundle_budget_mb"))} MB budget{(environment.TryGetValue("resumes", out var resumes) ? $", resumed {resumes} times" : "")}.\n"
        );
        text.Append(
            "- A rate holds when every scheduled arrival reached an outcome and none was refused, the backlog trend stayed within 1% of the rate, p99 stayed within the target, at most 0.1% of arrivals were picked up late by the harness, and every job reconciled. These are the rc.6 criteria.\n"
        );
        text.Append(
            "- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll.\n"
        );
        if (Read(directory, "histories/host-disk.json", VerifyJson.Default.DictionaryStringString) is { Count: > 0 } disk)
        {
            text.Append("\n| Disk, by phase and drive | Windows counters |\n|---|---|\n");
            // A key names its phase, or its database where one ran alone, and its drive: "pg | 1 d:".
            var rerun = plan.Providers.Except(providers).ToArray();
            foreach (
                var (key, value) in disk.Where(e => !e.Key.Split(' ').Intersect(rerun).Any())
                    .OrderBy(e => DiskPhaseRank(e.Key))
                    .ThenBy(e => e.Key, StringComparer.Ordinal)
            )
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Cell(key)} | {Cell(value)} |\n");
            }
        }
    }

    /// <summary>A set of results in one word, with how many scenarios or trials did not pass.</summary>
    private static string Grade(IEnumerable<CaseResult> results, string unit)
    {
        var rows = results.ToArray();
        if (rows.Length == 0)
        {
            return "no result";
        }
        var failed = rows.Where(r => r.Status == "FAIL").Select(r => (r.Id, r.Repetition)).Distinct().Count();
        var open = rows.Where(r => r.Status is not ("PASS" or "NOT_APPLICABLE" or "FAIL"))
            .Select(r => (r.Id, r.Repetition))
            .Distinct()
            .Count();
        return failed > 0 ? $"fail, {failed} {unit}{(failed == 1 ? "" : "s")}"
            : open > 0 ? $"incomplete, {open} {unit}{(open == 1 ? "" : "s")}"
            : rows.All(r => r.Status == "NOT_APPLICABLE") ? "skipped"
            : "pass";
    }

    /// <summary>The plain status word: INCONCLUSIVE in the JSON reads INCOMPLETE.</summary>
    internal static string Word(string status) => status == "INCONCLUSIVE" ? "INCOMPLETE" : status;

    internal static string Name(string provider) =>
        provider switch
        {
            "pg" => "PostgreSQL",
            "mssql" => "SQL Server",
            "sqlite" => "SQLite",
            "cockroach" => "CockroachDB",
            "yugabyte" => "YugabyteDB",
            "cockroach-cluster" => "CockroachDB (3-node)",
            "yugabyte-cluster" => "YugabyteDB (3-node)",
            _ => provider,
        };

    private static string Duration(double seconds) =>
        seconds >= 3600 ? $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min"
        : seconds >= 60 ? $"{(int)(seconds / 60)} min"
        : $"{seconds:F0} s";

    /// <summary>The write latency of a trial's drive while it ran, from the host's disk counters.</summary>
    private static string Disk(CaseResult trial) =>
        Value(trial, "disk_write_ms") is { } mean && Value(trial, "disk_write_p95_ms") is { } p95
            ? $"{Number(mean)} / {Number(p95)} ms"
            : "-";

    internal static string Milliseconds(double? ms) =>
        ms switch
        {
            null => "-",
            >= 1000 => string.Create(CultureInfo.InvariantCulture, $"{ms.Value / 1000:0.0} s"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{ms.Value:0} ms"),
        };

    /// <summary>The Markdown report as an offline page: its headings, tables, lines and quotes, every text HTML-encoded.</summary>
    public static string Html(string markdown, string status) =>
        "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Acta Verify</title>"
        + "<style>body{font:16px system-ui;max-width:1200px;margin:3rem auto;padding:0 1rem;color:#18222d}table{border-collapse:collapse;width:100%;font-size:14px;margin:1rem 0}td,th{padding:.5rem;border:1px solid #ccd;text-align:left}th{background:#eef}code{overflow-wrap:anywhere}blockquote{border-left:4px solid #165e38;margin:1rem 0;padding:.5rem 1rem;background:#f3f8f5}"
        + ".FAIL{color:#b21}.INCOMPLETE,.ABORTED{color:#854800}.PASS{color:#165e38}</style>"
        + Body(markdown, Word(status), "h1")
        + "</html>";

    /// <summary>
    /// The published report as a page of the site: the site's stylesheet and theme switch, and the font preloads, header
    /// and footer of <paramref name="framePage"/> (site/start.html; every page of the site shares them), around the same body
    /// as report.html, opened like every other page by a record line, the title, and the paragraph under it as the lede.
    /// A test keeps site/benchmark.html equal to this page of docs/reference/benchmark.md.
    /// </summary>
    public static string SitePage(string markdown, string framePage)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var (preloads, chrome, footer) = SiteFrame(framePage);
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var verdict = Array.Find(lines, line => line.StartsWith("# Acta Verify: ", StringComparison.Ordinal));
        var status = verdict is null ? "" : verdict["# Acta Verify: ".Length..].Trim();
        var lede = lines.Length > 1 ? Array.FindIndex(lines, 1, line => line.Length > 0) : -1;
        var head = "";
        if (
            lines[0].StartsWith("# ", StringComparison.Ordinal)
            && lede > 0
            && !lines[lede].StartsWith('#')
            && !lines[lede].StartsWith('|')
            && !lines[lede].StartsWith("- ", StringComparison.Ordinal)
            && !lines[lede].StartsWith("> ", StringComparison.Ordinal)
        )
        {
            head =
                "    <header class=\"wrap page-head\">\n      <p class=\"record\">Benchmark</p>\n"
                + (lines[0] == verdict ? $"      <h1 class=\"{WebUtility.HtmlEncode(status)}\">" : "      <h1>")
                + $"{Inline(lines[0][2..])}</h1>\n      <p class=\"lede\">{Inline(lines[lede])}</p>\n    </header>\n";
            lines = lines[(lede + 1)..];
        }

        return SiteHead.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("{preloads}", preloads, StringComparison.Ordinal)
            + chrome
            + "\n  <main id=\"content\">\n"
            + head
            + "    <div class=\"wrap benchmark\">\n"
            // A page headed by its title keeps that as its one h1, so the record's verdict heading sits a level below.
            + Body(string.Join('\n', lines), status, head.Length > 0 ? "h2" : "h1")
            + "    </div>\n  </main>\n"
            + footer
            + "\n</body>\n</html>\n";
    }

    /// <summary>What the benchmark page takes from another page of the site, so it opens and closes like all of them.</summary>
    private static (string Preloads, string Chrome, string Footer) SiteFrame(string page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var text = page.Replace("\r\n", "\n", StringComparison.Ordinal);
        string Cut(string from, string to)
        {
            var start = text.IndexOf(from, StringComparison.Ordinal);
            var end = start < 0 ? -1 : text.IndexOf(to, start, StringComparison.Ordinal);
            return end < 0
                ? throw new InvalidOperationException($"The site page to frame the benchmark page with has no {from.Trim()}.")
                : text[start..(end + to.Length)];
        }

        // The frame page marks its own links as the page the reader is on; here those links are Benchmark's.
        var chrome = Cut("  <a class=\"skip-link\"", "</header>")
            .Replace(" aria-current=\"page\"", "", StringComparison.Ordinal)
            .Replace("<a href=\"/benchmark\">", "<a href=\"/benchmark\" aria-current=\"page\">", StringComparison.Ordinal);
        return (
            string.Join('\n', text.Split('\n').Where(line => line.Contains("rel=\"preload\"", StringComparison.Ordinal))),
            chrome,
            Cut("  <footer class=\"site-footer\">", "</footer>")
        );
    }

    private const string SiteHead = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>Benchmark and release validation · Acta, durable execution for .NET</title>
          <meta name="description" content="The published Acta Verify run: every scenario on PostgreSQL, SQL Server and SQLite, its verdict, and the measured rates." />
          <link rel="canonical" href="https://useacta.net/benchmark" />
          <meta name="theme-color" content="#ffffff" />
          <meta property="og:type" content="website" />
          <meta property="og:site_name" content="Acta for .NET" />
          <meta property="og:title" content="Benchmark and release validation · Acta, durable execution for .NET" />
          <meta property="og:description" content="The published Acta Verify run: every scenario on PostgreSQL, SQL Server and SQLite, its verdict, and the measured rates." />
          <meta property="og:url" content="https://useacta.net/benchmark" />
          <meta property="og:image" content="https://useacta.net/assets/social-card.png" />
          <meta property="og:image:width" content="1200" />
          <meta property="og:image:height" content="630" />
          <meta property="og:image:alt" content="Acta: durable execution for .NET. Postgres, SQL Server, SQLite." />
          <meta name="twitter:card" content="summary_large_image" />
          <meta name="twitter:creator" content="@markovoncina" />
          <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
        {preloads}
          <link rel="stylesheet" href="/assets/site.css" />
          <script src="/assets/theme.js"></script>
          <style>
            .benchmark { padding-block: 28px var(--section); }
            .benchmark h1 { max-width: none; }
            h1.PASS, .benchmark .PASS { color: var(--link); }
            h1.FAIL, .benchmark .FAIL { color: var(--bad); }
            h1.INCOMPLETE, h1.ABORTED, .benchmark .INCOMPLETE, .benchmark .ABORTED { color: var(--amber); }
            .benchmark h2 { margin-top: 64px; }
            .benchmark h3 { margin-top: 40px; font-size: 1.25rem; }
            .benchmark p, .benchmark li { max-width: 80ch; color: var(--muted); }
            .benchmark ul { padding-left: 1.1em; }
            .benchmark :is(h2, h3, p) + :is(p, ul) { margin-top: 14px; }
            .benchmark li + li { margin-top: 10px; }
            .benchmark li::marker { color: var(--line); }
            .benchmark .table { margin-block: 18px 28px; overflow-x: auto; }
            .benchmark table { min-width: 100%; border-collapse: collapse; font-size: .9rem; font-variant-numeric: tabular-nums; }
            .benchmark th, .benchmark td { padding: 9px 24px 9px 0; border-bottom: 1px solid var(--outline); text-align: left; vertical-align: top; }
            .benchmark th { border-bottom-color: var(--line); color: var(--subtle); font-weight: 400; }
            .benchmark blockquote { margin: 18px 0; padding: 16px 20px; border-left: 2px solid var(--accent); background: var(--tint); }
            .benchmark code { font-size: .88em; overflow-wrap: anywhere; }
          </style>
        </head>
        <body>

        """;

    /// <summary>
    /// The report's Markdown as HTML: headings, tables, list items, quotes and paragraphs, every text HTML-encoded. A
    /// top-level heading renders as <paramref name="topHeading"/>, classed by <paramref name="status"/>.
    /// </summary>
    private static string Body(string markdown, string status, string topHeading)
    {
        var html = new StringBuilder();
        var table = false;
        var header = false;
        var list = false;
        foreach (var line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (table && !line.StartsWith('|'))
            {
                html.Append("</table></div>\n");
                table = false;
            }
            if (list && !line.StartsWith("- ", StringComparison.Ordinal))
            {
                html.Append("</ul>\n");
                list = false;
            }
            if (line.StartsWith('|'))
            {
                if (!table)
                {
                    html.Append("<div class=\"table\"><table>\n");
                    (table, header) = (true, true);
                }
                if (line.All(ch => ch is '|' or '-' or ':' or ' '))
                {
                    continue;
                }
                html.Append("<tr>");
                foreach (var cell in line.Trim().Trim('|').Replace("\\|", "\u0001", StringComparison.Ordinal).Split('|'))
                {
                    var tag = header ? "th" : "td";
                    html.Append(CultureInfo.InvariantCulture, $"<{tag}>{Inline(cell.Replace('\u0001', '|'))}</{tag}>");
                }
                html.Append("</tr>\n");
                header = false;
            }
            else if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                if (!list)
                {
                    html.Append("<ul>\n");
                    list = true;
                }
                html.Append(CultureInfo.InvariantCulture, $"<li>{Inline(line[2..])}</li>\n");
            }
            else if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                html.Append(
                    CultureInfo.InvariantCulture,
                    $"<{topHeading} class=\"{WebUtility.HtmlEncode(status)}\">{Inline(line[2..])}</{topHeading}>\n"
                );
            }
            else if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                html.Append(CultureInfo.InvariantCulture, $"<h3>{Inline(line[4..])}</h3>\n");
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                html.Append(CultureInfo.InvariantCulture, $"<h2>{Inline(line[3..])}</h2>\n");
            }
            else if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                html.Append(CultureInfo.InvariantCulture, $"<blockquote>{Inline(line[2..])}</blockquote>\n");
            }
            else if (line.Length > 0)
            {
                html.Append(CultureInfo.InvariantCulture, $"<p>{Inline(line)}</p>\n");
            }
        }
        if (table)
        {
            html.Append("</table></div>\n");
        }
        if (list)
        {
            html.Append("</ul>\n");
        }
        return html.ToString();
    }

    private static string Inline(string text) =>
        Strong().Replace(Code().Replace(WebUtility.HtmlEncode(text.Trim()), "<code>$1</code>"), "<strong>$1</strong>");

    private static int DiskPhaseRank(string key) =>
        key.StartsWith("before |", StringComparison.Ordinal) || key.StartsWith("at resume |", StringComparison.Ordinal) ? 0
        : key.StartsWith("after |", StringComparison.Ordinal) ? 2
        : 1;

    private static T? Read<T>(string directory, string name, JsonTypeInfo<T> type)
        where T : class
    {
        var path = Path.Combine(directory, name);
        return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), type) : null;
    }

    private static double? Value(CaseResult result, string metric) => result.Metrics.GetValueOrDefault(metric)?.Value;

    private static double? Median(IEnumerable<CaseResult> results, string metric)
    {
        double[] sorted = [.. results.Select(c => Value(c, metric)).OfType<double>().Order()];
        return sorted.Length == 0 ? null
            : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
            : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    internal static string Number(double? value) =>
        value switch
        {
            null => "-",
            >= 100 => value.Value.ToString("N0", CultureInfo.InvariantCulture),
            _ => value.Value.ToString("G3", CultureInfo.InvariantCulture),
        };

    private static string Cell(string? text) =>
        text?.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
        ?? "";

    [GeneratedRegex("`([^`]*)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex Strong();
}

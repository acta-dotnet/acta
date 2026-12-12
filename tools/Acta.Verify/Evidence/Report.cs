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
    public static string Markdown(string directory, RunResult result) => Write(directory, result, full: true, [], []);

    /// <summary>
    /// The report of a run published with its reruns. Each of <paramref name="databases"/> ran the whole suite again on
    /// some of the run's databases, and its cases stand for the run's there. Each of <paramref name="reruns"/> ran missed
    /// floors again on the same commit, and each missed cell's section lists every rerun trial. The verdict reads PASS
    /// after reruns when every failure left was a missed performance floor that its latest rerun held.
    /// </summary>
    public static string Markdown(
        string directory,
        RunResult result,
        IReadOnlyList<RunResult> reruns,
        IReadOnlyList<RunResult> databases
    ) => Write(directory, result, full: true, reruns, databases);

    /// <summary>The verdict, the verdict table and the claim lines; the console prints it at the end of a run.</summary>
    public static string Lead(string directory, RunResult result) => Write(directory, result, full: false, [], []);

    private static string Write(
        string directory,
        RunResult result,
        bool full,
        IReadOnlyList<RunResult> reruns,
        IReadOnlyList<RunResult> databases
    )
    {
        ArgumentNullException.ThrowIfNull(result);
        var plan = Read(directory, "resolved-plan.json", VerifyJson.Default.RunPlan)
            ?? throw new InvalidDataException("The bundle has no readable plan.");
        var environment = Read(directory, "environment.json", VerifyJson.Default.DictionaryStringString) ?? [];
        var providers = Protocol.KnownProviders.Where(plan.Providers.Contains).ToArray();
        // A database run again whole stands for the run there: the latest such rerun's cases replace the run's.
        var again = new Dictionary<string, RunResult>(StringComparer.Ordinal);
        foreach (var rerun in databases)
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
        var held = HeldOnRerun(result, reruns);
        var settled = again.Count > 0 && result.Status == "PASS" || PassedAfterReruns(plan, result, held);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"# Acta Verify: {(settled ? "PASS after reruns" : Word(result.Status))}\n\n");
        text.Append(
            CultureInfo.InvariantCulture,
            $"{Opening(plan, result, environment, providers)}{string.Concat(again.Select(a => FromRerun(result, a.Key, a.Value)))}\n\n"
        );
        VerdictTable(text, plan, cases, providers, held);
        foreach (var claim in Claims(plan, cases, providers, environment))
        {
            text.Append(CultureInfo.InvariantCulture, $"> {claim}\n\n");
        }
        if (!full)
        {
            return text.ToString();
        }
        RatesToRaise(text, plan, cases, providers);
        var measured = plan.Scenarios.Where(s => ScenarioRunner.PhaseOf(s) == "performance").ToArray();
        if (measured.Length > 0)
        {
            text.Append("## Performance\n\n");
            text.Append(
                plan.MeasurementGatesVerdict
                    ? "Each scenario's first written rate is its floor, which this suite requires to hold.\n\n"
                    : $"Performance is information in the {plan.SuiteName} suite; correctness decides its verdict.\n\n"
            );
            foreach (var scenario in measured)
            {
                Performance(text, plan, scenario, cases, providers, reruns);
            }
        }
        Correctness(text, plan, cases, providers);
        NotPassing(text, plan, result, reruns);
        Made(text, directory, plan, result, environment, [.. providers.Where(p => !again.ContainsKey(p))]);
        var named = again.Select(a => $"- {Name(a.Key)}'s rerun: `{a.Value.RunId}`.\n").ToList();
        if (reruns.Count > 0)
        {
            named.Add(
                $"- Reruns of the missed floors, on the same commit, in order: {string.Join(", ", reruns.Select(r => $"`{r.RunId}`"))}.\n"
            );
        }
        if (named.Count > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n{string.Concat(named)}\n");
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

    /// <summary>A run's failed cells, each a scenario on one database.</summary>
    private static IEnumerable<(string Id, string Provider)> Failing(RunResult result) =>
        result
            .Cases.Where(c => c.Provider != "harness" && c.Status is not ("PASS" or "NOT_APPLICABLE"))
            .Select(c => (c.Id, c.Provider))
            .Distinct();

    /// <summary>Whether a rerun ran the cell, and then whether it passed there: a case that passed, and none that did not.</summary>
    private static bool? HeldIn(RunResult rerun, (string Id, string Provider) cell)
    {
        var ran = rerun.Cases.Where(c => c.Id == cell.Id && c.Provider == cell.Provider).ToArray();
        return ran.Length == 0 ? null : ran.Any(c => c.Status == "PASS") && ran.All(c => c.Status is "PASS" or "NOT_APPLICABLE");
    }

    /// <summary>The run's failed cells that the latest rerun to run them held.</summary>
    private static HashSet<(string Id, string Provider)> HeldOnRerun(RunResult result, IReadOnlyList<RunResult> reruns) =>
        Failing(result).Where(cell => reruns.Select(r => HeldIn(r, cell)).LastOrDefault(h => h is not null) == true).ToHashSet();

    /// <summary>A failed run whose every failure is a missed performance floor that the latest rerun of it held.</summary>
    private static bool PassedAfterReruns(RunPlan plan, RunResult result, HashSet<(string Id, string Provider)> held) =>
        result.Status == "FAIL"
        && !result.HarnessError
        && held.Count > 0
        && result.Cases.All(c => c.Provider != "harness" || c.Status is "PASS" or "NOT_APPLICABLE")
        && Failing(result)
            .All(cell => held.Contains(cell) && plan.Scenarios.Any(s => s.Id == cell.Id && ScenarioRunner.PhaseOf(s) == "performance"));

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

    private static void VerdictTable(
        StringBuilder text,
        RunPlan plan,
        CaseResult[] cases,
        string[] providers,
        HashSet<(string Id, string Provider)> held
    )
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
        if (measured.Length > 0 && plan.MeasurementGatesVerdict)
        {
            Row("Performance floors", p => cases
                    .Where(c => c.Provider == p && c.Phase == "reconcile" && c.Status == "FAIL" && c.Measurement == "MISSED")
                    .ToArray()
                    is { Length: > 0 } missed
                    ? $"missed {missed.Length}" + (missed.All(c => held.Contains((c.Id, c.Provider))) ? ", held on rerun" : "")
                : cases.Any(c => c.Provider == p && c.Phase == "measure" && c.Status == "PASS" && measured.Any(s => s.Id == c.Id)) ? "held"
                : "not run");
        }
        foreach (var scenario in measured.Where(s => s.Headline is not null))
        {
            Row(scenario.Headline!, p => Headline(plan, scenario, cases, p));
        }
        text.Append('\n');
    }

    /// <summary>A scenario's result on a database in words: a ladder's confirmed or highest held rate, a drain's steady rate.</summary>
    private static string Headline(RunPlan plan, Scenario scenario, CaseResult[] cases, string provider)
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
        if (Confirmed(trials) is { } confirmed)
        {
            return $"{Number(Value(confirmed, "window_completed_rate"))} jobs/s";
        }
        return HeldEverywhere(plan, scenario, provider, trials) is { } held ? $"held {Number(held)}/s offered" : "held no written rate";
    }

    /// <summary>The confirmation trial that held, the higher one when both ran.</summary>
    private static CaseResult? Confirmed(IEnumerable<CaseResult> trials) =>
        trials.Where(t => t.Phase == "confirm" && Verdicts.RateOutcome(t) == "held").MaxBy(t => Value(t, "offered_rate"));

    /// <summary>The highest written rate held in every pass, or null when the floor missed.</summary>
    private static double? HeldEverywhere(RunPlan plan, Scenario scenario, string provider, CaseResult[] trials)
    {
        var passes = ScenarioRunner.Passes(plan, scenario);
        return ScenarioRunner
            .LadderRates(plan, scenario, provider)
            .TakeWhile(rate =>
                Enumerable
                    .Range(1, passes)
                    .All(pass =>
                        trials.Any(t =>
                            t.Phase == "measure"
                            && t.Repetition == pass
                            && Value(t, "offered_rate") == rate
                            && Verdicts.RateOutcome(t) == "held"
                        )
                    )
            )
            .Select(rate => (double?)rate)
            .LastOrDefault();
    }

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
                var passes = ScenarioRunner.Passes(plan, scenario);
                var window = ScenarioRunner.Window(plan, scenario, ScenarioRunner.LadderRates(plan, scenario, provider).Length);
                var workers = scenario.Workers[provider];
                var how = Wake(scenario, provider);
                var wake = how == "by polling" ? " polling for work" : $", woken {how}";
                yield return $"**{Number(Value(confirmed, "window_completed_rate"))} fully executed, durably completed jobs per second** on {Name(provider)}: "
                    + $"{workers} worker{(workers == 1 ? "" : "s")}{wake}, "
                    + $"{(scenario.JobsPerCall == 1 ? "one job" : $"{scenario.JobsPerCall} jobs")} per enqueue call, "
                    + $"up to {Number(ScenarioRunner.Calls(plan, scenario, provider))} calls in flight, "
                    + $"held {passes} × {window} s and {plan.Suite.ConfirmSeconds} s at {Number(Value(confirmed, "offered_rate"))}/s offered, "
                    + $"p99 {Milliseconds(Value(confirmed, "primary_latency_p99"))}, {environment.GetValueOrDefault("cpu_model", "this machine")}.";
            }
        }
    }

    private static void Performance(
        StringBuilder text,
        RunPlan plan,
        Scenario scenario,
        CaseResult[] cases,
        string[] providers,
        IReadOnlyList<RunResult> reruns
    )
    {
        Ladder(text, plan, scenario, cases, providers);
        var rerun = reruns
            .SelectMany(
                (r, i) =>
                    r
                        .Cases.Where(c => c.Id == scenario.Id && c.Phase is "measure" or "confirm" && providers.Contains(c.Provider))
                        .Select(c => (Number: i + 1, Trial: c))
            )
            .ToArray();
        if (rerun.Length == 0)
        {
            return;
        }
        text.Append(
            "Reruns of this scenario on the same commit, in order:\n\n| Database | Rerun | Offered/s | Completed/s | p99 | Disk write, mean / p95 | Result |\n|---|---:|---:|---:|---:|---:|---|\n"
        );
        foreach (var (number, trial) in rerun)
        {
            // A rerun's verdict for the cell is its own: a floor its reconcile called missed reads missed here too.
            var missed = reruns[number - 1]
                .Cases.FirstOrDefault(c =>
                    c.Id == scenario.Id && c.Provider == trial.Provider && c.Phase == "reconcile" && c.Measurement == "MISSED"
                );
            var outcome = missed is null ? Outcome(plan, scenario, trial) : $"missed: {Why(plan, scenario, trial)}";
            text.Append(
                CultureInfo.InvariantCulture,
                $"| {Name(trial.Provider)} | {number}{(trial.Phase == "confirm" ? ", confirm" : "")} | {Number(Value(trial, "offered_rate"))} | {Number(Value(trial, "window_completed_rate"))} | {Milliseconds(Value(trial, "primary_latency_p99"))} | {Disk(trial)} | {Cell(outcome)} |\n"
            );
        }
        text.Append('\n');
    }

    private static void Ladder(StringBuilder text, RunPlan plan, Scenario scenario, CaseResult[] cases, string[] providers)
    {
        text.Append(CultureInfo.InvariantCulture, $"### {scenario.Title}\n\n{scenario.Question}\n\n{Setup(plan, scenario, providers)}\n\n");
        if (scenario.Runner == "competitive-parity")
        {
            text.Append(
                "Informational single-engine profile (Result indicates clean completion and drain, not a performance floor gate).\n\n"
                    + "| Database | Sub-benchmark | Throughput | Start p50 / p99 | Return p50 / p99 | Durable p50 / p99 | Live / Alloc DB | Result |\n|---|---|---:|---:|---:|---:|---:|---|\n"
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
                    var durableText = PairMs(trial, "durable_completion_latency_p50", "durable_completion_latency_p99");
                    var dbText =
                        Value(trial, "database_live_storage") is { } live && Value(trial, "database_allocated_storage") is { } alloc
                            ? string.Create(CultureInfo.InvariantCulture, $"{live / 1048576.0:F1} / {alloc / 1048576.0:F1} MB")
                            : "-";
                    text.Append(
                        CultureInfo.InvariantCulture,
                        $"| {Name(provider)} | {expectedPhase} | {rateText} | {startText} | {returnText} | {durableText} | {dbText} | {Cell(trial.Status)} |\n"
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
                "| Database | Pass | Jobs | Steady rate, database clock | Whole cohort | Disk write, mean / p95 | Result |\n|---|---:|---:|---:|---:|---:|---|\n"
            );
            foreach (var provider in providers)
            {
                if (ScenarioRunner.Unwritten(scenario, provider) is { } reason)
                {
                    text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | | {Cell(reason)} |\n");
                    continue;
                }
                foreach (var trial in cases.Where(c => c.Provider == provider && c.Id == scenario.Id && c.Phase == "measure"))
                {
                    text.Append(
                        CultureInfo.InvariantCulture,
                        $"| {Name(provider)} | {trial.Repetition} | {Number(Value(trial, "intended_roots"))} | {Number(Value(trial, "db_steady_drain_rate"))} jobs/s | {Number(Value(trial, "db_drain_seconds"))} s | {Disk(trial)} | {Cell(Outcome(plan, scenario, trial))} |\n"
                    );
                }
            }
            text.Append('\n');
            return;
        }
        text.Append(
            "| Database | Offered/s | Pass | Completed/s | p99 | Disk write, mean / p95 | Result |\n|---|---:|---:|---:|---:|---:|---|\n"
        );
        foreach (var provider in providers)
        {
            if (ScenarioRunner.Unwritten(scenario, provider) is { } reason)
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | | | | | | {Cell(reason)} |\n");
                continue;
            }
            var trials = cases.Where(c => c.Provider == provider && c.Id == scenario.Id && c.Phase is "measure" or "confirm").ToArray();
            var rates =
                scenario.Runner == "rate-ladder" ? ScenarioRunner.LadderRates(plan, scenario, provider) : scenario.Rates[provider][..1];
            foreach (var rate in rates)
            {
                var atRate = trials
                    .Where(t => t.Phase == "measure" && Value(t, "offered_rate") == rate)
                    .OrderBy(t => t.Repetition)
                    .ToArray();
                if (atRate.Length == 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $"| {Name(provider)} | {Number(rate)} | | | | | not run by rule |\n");
                    continue;
                }
                foreach (var trial in atRate)
                {
                    // An overload trial offers its overload rate first and the written rate after it.
                    var offered = Value(trial, "overload_rate") is { } overload ? $"{Number(overload)}, then {Number(rate)}" : Number(rate);
                    text.Append(
                        CultureInfo.InvariantCulture,
                        $"| {Name(provider)} | {offered} | {trial.Repetition} | {Number(Value(trial, "window_completed_rate"))} | {Milliseconds(Value(trial, "primary_latency_p99"))} | {Disk(trial)} | {Cell(Outcome(plan, scenario, trial))} |\n"
                    );
                }
            }
            foreach (var trial in trials.Where(t => t.Phase == "confirm"))
            {
                text.Append(
                    CultureInfo.InvariantCulture,
                    $"| {Name(provider)} | {Number(Value(trial, "offered_rate"))} | confirm, {Number(Value(trial, "scheduled_window_seconds"))} s | {Number(Value(trial, "window_completed_rate"))} | {Milliseconds(Value(trial, "primary_latency_p99"))} | {Disk(trial)} | {Cell(Outcome(plan, scenario, trial))} |\n"
                );
            }
        }
        text.Append('\n');
        if (scenario.Runner == "rate-ladder")
        {
            var written = providers.Where(p => ScenarioRunner.Unwritten(scenario, p) is null).ToArray();
            if (written.Length > 0)
            {
                var summary = string.Join("; ", written.Select(p => $"{Name(p)} {HighestText(plan, scenario, cases, p)}"));
                text.Append(CultureInfo.InvariantCulture, $"Highest rate held in every pass: {summary}.\n\n");
            }
        }
    }

    /// <summary>
    /// The written rates that ask too little: a ladder that held every rate in every pass found no ceiling, and a floor
    /// that also held its probe at <see cref="ScenarioRunner.FloorProbeFactor"/> times its rate. Neither decides the verdict.
    /// </summary>
    private static void RatesToRaise(StringBuilder text, RunPlan plan, CaseResult[] cases, string[] providers)
    {
        var lines = new List<string>();
        foreach (var scenario in plan.Scenarios.Where(s => s.Runner == "rate-ladder"))
        {
            foreach (var provider in providers.Where(p => ScenarioRunner.Unwritten(scenario, p) is null))
            {
                var trials = cases.Where(c => c.Provider == provider && c.Id == scenario.Id).ToArray();
                var rates = ScenarioRunner.LadderRates(plan, scenario, provider);
                if (rates.Length > 1 && HeldEverywhere(plan, scenario, provider, trials) == rates[^1])
                {
                    lines.Add(
                        $"- **{scenario.Title}** on {Name(provider)}: every written rate held, up to {Number(rates[^1])}/s, so the ladder found no ceiling."
                    );
                }
                if (trials.FirstOrDefault(t => t.Phase == "headroom" && Verdicts.RateOutcome(t) == "held") is { } probe)
                {
                    lines.Add(
                        $"- **{scenario.Title}** on {Name(provider)}: the floor of {Number(rates[0])}/s also held at {Number(Value(probe, "offered_rate"))}/s."
                    );
                }
            }
        }
        if (lines.Count == 0)
        {
            return;
        }
        text.Append("## Rates to raise\n\n");
        text.Append("These written rates ask less than the database ran; they decide nothing in this run.\n\n");
        foreach (var line in lines)
        {
            text.Append(line).Append('\n');
        }
        text.Append('\n');
    }

    private static string HighestText(RunPlan plan, Scenario scenario, CaseResult[] cases, string provider)
    {
        var trials = cases.Where(c => c.Provider == provider && c.Id == scenario.Id).ToArray();
        var held = HeldEverywhere(plan, scenario, provider, trials);
        var rates = ScenarioRunner.LadderRates(plan, scenario, provider);
        return held is null ? "none, the floor missed"
            : held == rates[^1] ? $"{Number(held)}/s, every written rate, so the ceiling is above the ladder"
            : $"{Number(held)}/s";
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
        : ScenarioRunner.Wakeup(scenario, provider) == "redis" ? "through Redis"
        : "by polling";

    private static double P99Target(RunPlan plan, Scenario scenario) => scenario.P99Ms ?? plan.Policy("measurement", "default_p99_ms");

    /// <summary>
    /// What a measured trial says about its rate, with what ended a miss in plain words, and the deadlocks the database
    /// detected meanwhile, when there were any.
    /// </summary>
    private static string Outcome(RunPlan plan, Scenario scenario, CaseResult trial)
    {
        var deadlocks = Value(trial, "deadlocks") is > 0 and var count ? $"; {Number(count)} deadlocks" : "";
        // An overload runs past its p99 target by design; its verdict is whether the backlog grew and then fell back.
        if (scenario.Runner == "overload")
        {
            return (
                    trial.Status == "PASS" && trial.Reason is null
                        ? "pass: the backlog grew, then fell back"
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

    private static void NotPassing(StringBuilder text, RunPlan plan, RunResult result, IReadOnlyList<RunResult> reruns)
    {
        var failing = result.Cases.Where(c => c.Status is not ("PASS" or "NOT_APPLICABLE")).ToArray();
        if (failing.Length == 0)
        {
            return;
        }
        text.Append("## What did not pass\n\n");
        // A scenario's closing coverage check is left out where the scenario's own trial did not pass: it only repeats the
        // cause. A missed floor is a finding of its own and always stays.
        foreach (
            var c in failing.Where(c =>
                c.Phase != "reconcile"
                || c.Measurement == "MISSED"
                || !failing.Any(o => o.Id == c.Id && o.Provider == c.Provider && o.Phase != "reconcile")
            )
        )
        {
            var scenario = plan.Scenarios.FirstOrDefault(s => s.Id == c.Id);
            var where = c.Provider == "harness" ? "the harness" : Name(c.Provider);
            var reason = c.Reason ?? "no reason recorded";
            if (
                c.Measurement == "MISSED"
                && scenario is not null
                && FloorPass().Match(reason) is { Success: true } pass
                && FloorMiss(plan, scenario, result.Cases, c.Provider, int.Parse(pass.Groups[1].Value, CultureInfo.InvariantCulture))
                    is { } why
            )
            {
                reason = $"{reason.TrimEnd('.')}: {why}.";
            }
            var file = c.Evidence.FirstOrDefault(e => e.StartsWith("histories/", StringComparison.Ordinal));
            var ran = reruns.Select(r => HeldIn(r, (c.Id, c.Provider))).OfType<bool>().ToArray();
            var rerun =
                ran.Length == 0
                    ? ""
                    : $" Reruns on the same commit: held in {ran.Count(h => h)} of {ran.Length}{(ran[^1] ? ", the last one included" : ", not the last one")}.";
            text.Append(
                CultureInfo.InvariantCulture,
                $"- **{scenario?.Title ?? c.Id}** on {where}, {Word(c.Status).ToLowerInvariant()}: {reason}{(file is null ? "" : $" (`{file}`)")}{rerun}\n"
            );
        }
        text.Append('\n');
    }

    /// <summary>What ended pass <paramref name="pass"/> at a ladder's floor.</summary>
    private static string? FloorMiss(RunPlan plan, Scenario scenario, IEnumerable<CaseResult> cases, string provider, int pass)
    {
        var floor = ScenarioRunner.LadderRates(plan, scenario, provider).FirstOrDefault();
        return
            cases.FirstOrDefault(c =>
                c.Provider == provider
                && c.Id == scenario.Id
                && c.Phase == "measure"
                && c.Repetition == pass
                && Value(c, "offered_rate") == floor
                && Verdicts.RateOutcome(c) == "missed"
            )
                is { } trial
            ? Why(plan, scenario, trial)
            : null;
    }

    /// <summary>The pass a floor miss names, as CoveragePolicy words it.</summary>
    [GeneratedRegex(@"^Pass (\d+) missed the floor")]
    private static partial Regex FloorPass();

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
        var wholeSuite = plan.Suite.Scenarios.Count == plan.Scenarios.Count;
        var planned = Protocol.KnownProviders.Where(plan.Providers.Contains).ToArray();
        var command =
            (
                wholeSuite
                    ? $"acta-verify {plan.SuiteName}"
                    : $"acta-verify run {string.Join(' ', plan.Scenarios.Select(s => s.Id))} --suite {plan.SuiteName}"
            )
            + $" --db {(planned.SequenceEqual(Protocol.AllProviders) ? "all" : string.Join(",", planned))}"
            + (plan.Seed == 1729 ? "" : $" --seed {plan.Seed}");
        text.Append("## How this run was made\n\n");
        text.Append(CultureInfo.InvariantCulture, $"- Command: `{command}`.\n");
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
            // One record per performance cell; a bundle from before the per-cell hold kept one for the whole database.
            string[] cells =
            [
                .. environment
                    .Where(e => e.Key.StartsWith($"disk_quiet_before_{provider}_", StringComparison.Ordinal))
                    .Select(e => e.Value),
            ];
            var quiet =
                cells.Length > 0
                    ? $"quiet before {cells.Count(c => c.StartsWith("yes", StringComparison.Ordinal))} of {cells.Length} cells"
                    : environment.GetValueOrDefault($"disk_quiet_before_{provider}");
            text.Append(
                CultureInfo.InvariantCulture,
                $"- {Name(provider)}: peak {Number(peak)} database connections{(quiet is null ? "" : $"; disk before measuring: {quiet}")}.\n"
            );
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
                $"- Wall time: {string.Join(", ", walls)}; correctness runs on every database at once, chaos one database at a time.\n"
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
            "- p99 runs from an arrival's scheduled instant to its job's durable completion, or to the enqueue call's answer in an enqueue-only scenario. A scenario that streams arrivals to one worker in one namespace runs that worker in the process that enqueues, as a single Acta host does: it shares that process's heap and thread pool and the enqueue calls' connection pool, and each enqueue wakes it at once. A worker process claims again while its claims return jobs; after an empty claim it waits up to its 1 s safety poll, or until Redis wakes it where the setup says so.\n"
        );
        if (Read(directory, "histories/host-disk.json", VerifyJson.Default.DictionaryStringString) is { Count: > 0 } disk)
        {
            text.Append("\n| Disk, by phase and drive | Windows counters |\n|---|---|\n");
            // A key names its phase, its database where it ran one, and its drive: "chaos pg | 1 d:".
            var rerun = planned.Except(providers).ToArray();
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
    /// The published report as a page of the site: the site's stylesheet and theme switch, and the header bar and footer
    /// of <paramref name="framePage"/> (site/start.html; every page of the site shares them), around the same body
    /// as report.html, opened like every other page by a record line, the title, and the paragraph under it as the lede.
    /// A test keeps site/benchmark.html equal to this page of docs/reference/benchmark.md.
    /// </summary>
    public static string SitePage(string markdown, string framePage)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var (chrome, footer) = SiteFrame(framePage);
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
                "<header class=\"wrap page-head\">\n  <p class=\"record\">Benchmark</p>\n"
                + (lines[0] == verdict ? $"  <h1 class=\"{WebUtility.HtmlEncode(status)}\">" : "  <h1>")
                + $"{Inline(lines[0][2..])}</h1>\n  <p class=\"lede\">{Inline(lines[lede])}</p>\n</header>\n";
            lines = lines[(lede + 1)..];
        }

        return SiteHead.Replace("\r\n", "\n", StringComparison.Ordinal)
            + chrome
            + "\n<main id=\"content\">\n"
            + head
            + "<div class=\"wrap benchmark\">\n"
            // A page headed by its title keeps that as its one h1, so the record's verdict heading sits a level below.
            + Body(string.Join('\n', lines), status, head.Length > 0 ? "h2" : "h1")
            + "</div>\n"
            + footer
            + "</main>\n</body>\n</html>\n";
    }

    /// <summary>
    /// The header bar and the footer of a site page, so the benchmark page carries the same ones as the rest of the site;
    /// the footer moves to the benchmark page's indentation, directly inside its main.
    /// </summary>
    private static (string Chrome, string Footer) SiteFrame(string page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var text = page.Replace("\r\n", "\n", StringComparison.Ordinal);
        const string chromeOpen = "  <div class=\"chrome\">";
        const string chromeClose = "\n  </div>\n";
        const string footerOpen = "<footer class=\"site-footer\">";
        const string footerClose = "</footer>";
        var chromeStart = text.IndexOf(chromeOpen, StringComparison.Ordinal);
        var chromeEnd = chromeStart < 0 ? -1 : text.IndexOf(chromeClose, chromeStart, StringComparison.Ordinal);
        var footerStart = text.IndexOf(footerOpen, StringComparison.Ordinal);
        var footerEnd = footerStart < 0 ? -1 : text.IndexOf(footerClose, footerStart, StringComparison.Ordinal);
        if (chromeEnd < 0 || footerEnd < 0)
        {
            throw new InvalidOperationException("The site page has no header bar or no footer to frame the benchmark page with.");
        }

        var lineStart = text.LastIndexOf('\n', footerStart) + 1;
        var cut = new string(' ', Math.Max(0, footerStart - lineStart - 2));
        var footer = string.Join(
            '\n',
            text[lineStart..(footerEnd + footerClose.Length)]
                .Split('\n')
                .Select(line => line.StartsWith(cut, StringComparison.Ordinal) ? line[cut.Length..] : line)
        );
        // The frame page marks its own header link as the page the reader is on; here that link is Benchmark's.
        var chrome = text[chromeStart..(chromeEnd + chromeClose.Length - 1)]
            .Replace(" aria-current=\"page\"", "", StringComparison.Ordinal)
            .Replace("<a href=\"/benchmark\">", "<a href=\"/benchmark\" aria-current=\"page\">", StringComparison.Ordinal);
        return (chrome, footer + "\n");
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
          <meta name="theme-color" content="#0B0E15" />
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
          <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
          <link rel="preload" href="assets/fonts/ibm-plex-sans-latin.woff2" as="font" type="font/woff2" crossorigin />
          <style>
            @font-face { font-family: "Fraunces"; font-style: normal; font-weight: 400 600; font-display: swap; src: url(assets/fonts/fraunces-latin.woff2) format("woff2"); }
            @font-face { font-family: "IBM Plex Sans"; font-style: normal; font-weight: 400 600; font-display: swap; src: url(assets/fonts/ibm-plex-sans-latin.woff2) format("woff2"); }
            @font-face { font-family: "IBM Plex Mono"; font-style: normal; font-weight: 400; font-display: swap; src: url(assets/fonts/ibm-plex-mono-400-latin.woff2) format("woff2"); }
            .benchmark { padding-block: 1.5rem 5rem; }
            .benchmark h1 { max-width: none; }
            .page-head h1.PASS, .benchmark .PASS { color: var(--verdi); }
            .page-head h1.FAIL, .benchmark .FAIL { color: var(--bad); }
            .page-head h1.INCOMPLETE, .page-head h1.ABORTED, .benchmark .INCOMPLETE, .benchmark .ABORTED { color: var(--oxide); }
            .benchmark h2 { margin-block-start: 3rem; }
            .benchmark h3 { font-family: var(--serif); font-weight: 500; font-size: 1.35rem; margin-block: 2.25rem .5rem; }
            .benchmark p, .benchmark li { color: var(--muted); max-width: 80ch; }
            .benchmark .table { overflow-x: auto; margin-block: 1rem 1.5rem; }
            .benchmark table { border-collapse: collapse; min-width: 100%; font-size: .9rem; font-variant-numeric: tabular-nums; }
            .benchmark th, .benchmark td { padding: .5rem .75rem; border-bottom: 1px solid var(--hair); text-align: left; vertical-align: top; }
            .benchmark th { color: var(--faint); font-weight: 500; }
            .benchmark blockquote { margin: 1.5rem 0; padding: 1rem 1.25rem; border-left: 3px solid var(--verdi); background: var(--verdi-wash); border-radius: 0 var(--r-card) var(--r-card) 0; }
            .benchmark code { font-family: var(--mono); font-size: .85em; color: var(--code-inline); overflow-wrap: anywhere; }
          </style>
          <link rel="stylesheet" href="assets/site.css" />
          <script src="assets/theme.js"></script>
        </head>
        <body>
          <a class="skip-link" href="#content">Skip to content</a>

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

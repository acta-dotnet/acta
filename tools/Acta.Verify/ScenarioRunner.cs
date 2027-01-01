using System.Globalization;

namespace Acta.Verify;

/// <summary>What a runner is given: the plan, its scenario, the database, the bundle, and where it records results.</summary>
internal sealed record ScenarioRun(
    RunPlan Plan,
    Scenario Scenario,
    OwnedProvider Environment,
    EvidenceBundle Bundle,
    Func<CaseResult, Task<CaseResult>> Record,
    CancellationToken Ct
)
{
    public string Provider => Environment.Provider;
}

/// <summary>
/// Runs a plan's scenarios on one database, each by the runner its file names. A runner is the only place a scenario's
/// behaviour lives in code: its workload, topology, rates and target come from the file.
/// </summary>
public static class ScenarioRunner
{
    private static readonly Dictionary<string, Func<ScenarioRun, Task>> Runners = new(StringComparer.Ordinal)
    {
        ["rate-ladder"] = RateLadderAsync,
        ["drain"] = DrainAsync,
        ["competitive-parity"] = CompetitiveParityCase.RunAsync,
        ["overload"] = OverloadAsync,
        ["verify"] = r => RepeatAsync(r, n => TrialRunner.VerifyAsync(r, n)),
        ["fault"] = r => RepeatAsync(r, n => FaultCaseRunner.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, n, r.Ct)),
        ["chaos"] = async r => await r.Record(await ChaosCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct)),
        ["storage"] = async r => await r.Record(await StorageCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct)),
        ["scheduling"] = async r => await r.Record(await SchedulingCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct)),
        ["race"] = r => RepeatAsync(r, n => RaceCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["transaction"] = r => RepeatAsync(r, n => TransactionCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["registration"] = r => RepeatAsync(r, n => RegistrationCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["schema-upgrade"] = r => RepeatAsync(r, n => SchemaUpgradeCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["reply-loss"] = r => RepeatAsync(r, n => ReplyLossCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["connectivity"] = r => RepeatAsync(r, n => ConnectivityCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["stale-attempt"] = r => RepeatAsync(r, n => StaleAttemptCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["timeout-wakeup"] = r => RepeatAsync(r, n => TimeoutAndWakeupCases.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["outbox"] = r => RepeatAsync(r, n => OutboxCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct, n)),
        ["node-stop"] = r => RepeatAsync(r, n => NodeStopCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, n, r.Ct)),
        ["mass-orphan"] = r => RepeatAsync(r, n => MassOrphanCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, n, r.Ct)),
        ["cross-node-stamps"] = async r =>
            await r.Record(await CrossNodeStampCase.RunAsync(r.Plan, r.Scenario, r.Environment, r.Bundle, r.Ct)),
    };

    // Every scenario writes these; a runner missing from the tables below reads nothing else.
    private static readonly string[] CommonFields = ["title", "question", "runner", "skip"];
    private static readonly string[] LoadFields =
    [
        "work",
        "workers",
        "executors",
        "namespaces",
        "calls",
        "jobs_per_call",
        "lanes",
        "lane",
        "concurrency_key",
    ];

    /// <summary>The fields each runner reads beyond the common ones.</summary>
    private static readonly Dictionary<string, string[]> FieldNames = new(StringComparer.Ordinal)
    {
        ["rate-ladder"] = [.. LoadFields, "headline", "rates", "seconds", "admission_only", "p99_ms", "settings"],
        ["drain"] = [.. LoadFields, "headline", "jobs", "settings"],
        ["competitive-parity"] = [.. LoadFields, "rates", "jobs", "seconds", "p99_ms", "settings"],
        ["overload"] = [.. LoadFields, "rates", "seconds", "p99_ms"],
        ["verify"] = ["work", "jobs", "lanes", "lane", "concurrency_key", "settings"],
        ["fault"] = ["work"],
        ["chaos"] = ["jobs", "workers", "executors", "seconds", "settings"],
        ["node-stop"] = ["jobs", "workers", "executors", "settings"],
        ["mass-orphan"] = ["jobs", "workers", "executors"],
        ["cross-node-stamps"] = ["jobs"],
        ["storage"] = ["settings"],
    };

    /// <summary>The settings each runner reads.</summary>
    private static readonly Dictionary<string, string[]> SettingNames = new(StringComparer.Ordinal)
    {
        ["rate-ladder"] = ["background", "background_state", "queries_per_second", "storage_limit"],
        ["drain"] = ["hold_snapshot"],
        ["competitive-parity"] = ["drain_10ms_jobs", "unpaced_jobs", "unpaced_calls", "latency_seconds"],
        ["verify"] = ["send_signal", "signal_copies"],
        ["chaos"] = ["step_ms", "busy_kills", "charge_ms"],
        ["node-stop"] = ["step_ms"],
        ["storage"] = ["populations"],
    };

    // The harness registers the work definition in these namespaces only.
    private static readonly string[] ChildNamespaces = ["verify", "verify-other"];

    /// <summary>Whether the <paramref name="runner"/> runner reads the scenario field <paramref name="field"/>.</summary>
    public static bool Reads(string runner, string field) =>
        CommonFields.Contains(field) || FieldNames.GetValueOrDefault(runner, []).Contains(field);

    /// <summary>The runners a scenario file may name.</summary>
    public static IReadOnlyCollection<string> Names => Runners.Keys;

    /// <summary>
    /// Refuses a scenario whose runner does not exist, that writes a setting its runner does not read, that asks for
    /// more namespaces than the harness registers, or that writes load without matching topology or with no rate to start at.
    /// </summary>
    public static void Validate(Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (!Runners.ContainsKey(scenario.Runner))
        {
            throw new InvalidOperationException($"Scenario {scenario.Id} names the runner {scenario.Runner}, which does not exist.");
        }
        if (scenario.Settings.Keys.FirstOrDefault(k => !SettingNames.GetValueOrDefault(scenario.Runner, []).Contains(k)) is { } unread)
        {
            throw new InvalidOperationException(
                $"Scenario {scenario.Id} writes the setting {unread}, which the {scenario.Runner} runner does not read."
            );
        }
        if (
            scenario.Namespaces.Values.Any(n => n < 1 || n > RuntimeHost.LoadNamespaces.Length)
            || scenario.Work.Any(w => !ChildNamespaces.Contains(w.ChildNamespace))
        )
        {
            throw new InvalidOperationException(
                $"Scenario {scenario.Id} writes namespaces the harness does not register: 1 to {RuntimeHost.LoadNamespaces.Length}, and children in {string.Join(" or ", ChildNamespaces)}."
            );
        }
        var active = scenario.Runner switch
        {
            "rate-ladder" or "overload" or "competitive-parity" => scenario.Rates.Keys,
            "drain" or "chaos" or "node-stop" or "mass-orphan" or "cross-node-stamps" => scenario.Jobs.Keys,
            _ => [],
        };
        foreach (var provider in active.Where(p => !scenario.Skip.ContainsKey(p)))
        {
            if (
                scenario.Runner is "rate-ladder" or "overload" && scenario.Rates[provider] is not [> 0]
                || scenario.Runner == "competitive-parity" && scenario.Rates[provider].Length == 0
            )
            {
                throw new InvalidOperationException(
                    $"Scenario {scenario.Id} writes {scenario.Rates[provider].Length} rates for {provider}; a ladder and an overload start at one."
                );
            }
            if (scenario.Runner == "competitive-parity" && (!scenario.Jobs.TryGetValue(provider, out var parityJobs) || parityJobs <= 0))
            {
                throw new InvalidOperationException(
                    $"Scenario {scenario.Id} writes competitive-parity for {provider} without positive jobs."
                );
            }
            if (scenario.Runner == "cross-node-stamps")
            {
                if (!Protocol.IsCluster(provider))
                {
                    throw new InvalidOperationException(
                        $"Scenario {scenario.Id} targets {provider}, but cross-node-stamps requires a cluster provider."
                    );
                }
                if (scenario.Jobs[provider] < 3)
                {
                    throw new InvalidOperationException(
                        $"Scenario {scenario.Id} writes cross-node-stamps for {provider} with fewer than 3 jobs."
                    );
                }
                continue;
            }
            if (scenario.Runner == "node-stop")
            {
                if (!Protocol.IsCluster(provider))
                {
                    throw new InvalidOperationException(
                        $"Scenario {scenario.Id} targets {provider}, but node-stop requires a cluster provider."
                    );
                }
                if (!scenario.Workers.TryGetValue(provider, out var clusterWorkers) || clusterWorkers <= 0)
                {
                    throw new InvalidOperationException($"Scenario {scenario.Id} writes load for {provider} without positive workers.");
                }
                if (scenario.Jobs[provider] <= 0)
                {
                    throw new InvalidOperationException($"Scenario {scenario.Id} writes node-stop for {provider} without positive jobs.");
                }
                if (scenario.SettingOrNull("step_ms", provider) is not > 0)
                {
                    throw new InvalidOperationException(
                        $"Scenario {scenario.Id} writes node-stop for {provider} without positive step_ms."
                    );
                }
                continue;
            }
            if (!scenario.Workers.TryGetValue(provider, out var workers) || workers <= 0 || !scenario.Namespaces.ContainsKey(provider))
            {
                throw new InvalidOperationException(
                    $"Scenario {scenario.Id} writes load for {provider} without workers and namespaces for it."
                );
            }
            if (scenario.Runner == "mass-orphan" && scenario.Executors is not null)
            {
                throw new InvalidOperationException($"Scenario {scenario.Id} runs on product defaults and must not set executors.");
            }
            if (scenario.Runner == "mass-orphan" && !MassOrphanCase.Fits(scenario.Jobs[provider], workers))
            {
                var perWorker = MassOrphanCase.DefaultExecutors(MassOrphanCase.FullDefaultPoolCpus);
                throw new InvalidOperationException(
                    $"Scenario {scenario.Id} writes {scenario.Jobs[provider]} jobs for {provider}: more than {MassOrphanCase.MinimumJobs} "
                        + $"are owed, and {workers} workers of {perWorker} executors must hold them all at once."
                );
            }
        }
    }

    /// <summary>
    /// A run's phases in order: performance measures one database at a time on a quiet box; correctness and faults run
    /// on every database at once, since they judge outcomes rather than time; chaos, which drives a fleet to
    /// saturation, runs one server at a time again, with SQLite's beside them.
    /// </summary>
    public static readonly string[] Phases = ["performance", "correctness", "chaos"];

    /// <summary>The phase <paramref name="scenario"/> runs in.</summary>
    public static string PhaseOf(Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        return scenario.Group switch
        {
            "performance" => "performance",
            "chaos" => "chaos",
            _ => "correctness",
        };
    }

    /// <summary>The suites' answers to which ladders climb past their written rate.</summary>
    public static readonly string[] Climbs = ["none", "headlines", "all"];

    /// <summary>The steps a ladder's rates take between a rate and ten times it, so one step is about 5%.</summary>
    private const int StepsPerDecade = 48;

    /// <summary>Whether a ladder looks for the highest rate it holds instead of one it holds at or below its written rate.</summary>
    public static bool ClimbsPast(Suite suite, Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(suite);
        ArgumentNullException.ThrowIfNull(scenario);
        return suite.Climbs == "all" || suite.Climbs == "headlines" && scenario.Headline is not null;
    }

    /// <summary>A measured window: the scenario's own, else the suite's.</summary>
    public static int Window(RunPlan plan, Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        return scenario.Seconds ?? plan.Suite.WindowSeconds;
    }

    /// <summary>
    /// The trial a ladder runs after <paramref name="trials"/>, given in the order they ran, or null once it has its answer:
    /// the highest rate held. A ladder starts at its written rate, or lower where <paramref name="pace"/> says this machine
    /// runs under half of what was written. While nothing holds it goes down, past what the last miss completed and in
    /// growing steps. One that <see cref="ClimbsPast"/> also goes up while everything holds, and then halves the gap
    /// between the highest rate held and the lowest missed until they are one step apart. A headline holds its rate again over
    /// the suite's confirmation window, going down until it does. Below one a second nothing is left to try.
    /// </summary>
    public static (string Phase, double Rate)? Next(
        RunPlan plan,
        Scenario scenario,
        string provider,
        IReadOnlyList<CaseResult> trials,
        double pace = 1
    )
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(trials);
        double written = scenario.Rates[provider][0];
        if (trials.Any(t => Verdicts.RateOutcome(t) is "failed" or "harness error"))
        {
            return null;
        }
        var confirmations = trials.Where(t => t.Phase == "confirm").ToArray();
        if (confirmations.Length > 0)
        {
            // Halfway to what the miss completed: a database that collapses over the long window is far below its last rate.
            var last = confirmations[^1];
            return Held(last)
                ? null
                : Offer("confirm", Math.Min(StepOf(last) - (1 << (confirmations.Length - 1)), (StepOf(last) + BelowCompleted(last)) >> 1));
        }
        var measured = trials.Where(t => t.Phase == "measure").ToArray();
        if (measured.Length == 0)
        {
            return Offer("measure", pace < 0.5 ? StepBelow(written * pace) : 0);
        }
        var missed = measured.Where(t => !Held(t)).Select(StepOf).ToArray();
        if (missed.Length == measured.Length)
        {
            return Offer("measure", Math.Min(missed.Min() - (1 << (missed.Length - 1)), BelowCompleted(measured[^1])));
        }
        var held = measured.Where(Held).Select(StepOf).Max();
        if (ClimbsPast(plan.Suite, scenario))
        {
            if (missed.Length == 0)
            {
                return Offer("measure", held + 3 * (1 << (measured.Length - 1)));
            }
            if (missed.Min() - held > 1)
            {
                return Offer("measure", held + (missed.Min() - held) / 2);
            }
        }
        return scenario.Headline is not null && plan.Suite.ConfirmSeconds > 0 ? Offer("confirm", held) : null;

        int StepOf(CaseResult trial) => (int)Math.Round(StepsPerDecade * Math.Log10(trial.Metrics["offered_rate"].Value!.Value / written));
        int StepBelow(double rate) => (int)Math.Floor(StepsPerDecade * Math.Log10(rate / written));
        int BelowCompleted(CaseResult trial) =>
            StepBelow(0.9 * Math.Max(1, trial.Metrics.GetValueOrDefault("window_completed_rate")?.Value ?? 0));
        (string, double)? Offer(string phase, int step) => Rate(written, step) is >= 1 and var rate ? (phase, rate) : null;
    }

    /// <summary>The rate <paramref name="steps"/> steps above the written one, in three significant digits.</summary>
    private static double Rate(double written, int steps) =>
        steps == 0
            ? written
            : double.Parse(
                (written * Math.Pow(10, steps / (double)StepsPerDecade)).ToString("G3", CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture
            );

    /// <summary>The repetitions of one bounded trial: the suite's for a fault scenario, one otherwise.</summary>
    public static int Repetitions(RunPlan plan, Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        return scenario.Group == "faults" ? plan.Suite.FaultRepetitions : 1;
    }

    /// <summary>The enqueue calls a measured trial keeps in flight: the scenario's, else the harness's for the database.</summary>
    public static int Calls(RunPlan plan, Scenario scenario, string provider)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        return scenario.Calls.TryGetValue(provider, out var calls) ? calls : (int)plan.Policy("measurement", "producer_calls", provider);
    }

    /// <summary>The jobs a verification trial submits: the scenario's cohort, else the harness's verification count.</summary>
    public static int VerificationJobs(RunPlan plan, Scenario scenario, string provider)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(scenario);
        return scenario.Jobs.GetValueOrDefault(provider, (int)plan.Policy("measurement", "verification_jobs"));
    }

    /// <summary>
    /// Runs <paramref name="scenarios"/> on one database in order, printing before each how far the database is and
    /// about how long its remaining scenarios take by <paramref name="estimate"/>. A scenario that skips the database,
    /// or writes no load for it, records why and does not run.
    /// </summary>
    internal static async Task RunAsync(
        RunPlan plan,
        IReadOnlyList<Scenario> scenarios,
        OwnedProvider environment,
        EvidenceBundle bundle,
        Action<CaseResult> emit,
        Func<Scenario, double> estimate,
        CancellationToken ct
    )
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var lastRecorded = started;
        for (var index = 0; index < scenarios.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var scenario = scenarios[index];
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMinutes;
            var left = scenarios.Skip(index).Sum(estimate) / 60;
            Console.WriteLine(
                $"[{environment.Provider} {index + 1}/{scenarios.Count} {scenario.Id} | {elapsed:F0} min in | about {left:F0} min left]"
            );
            var run = new ScenarioRun(plan, scenario, environment, bundle, RecordAsync, ct);
            if (Unwritten(scenario, environment.Provider) is { } skipped)
            {
                await RecordAsync(CaseResult.NotApplicable(scenario.Id, environment.Provider, skipped));
                continue;
            }
            try
            {
                await Runners[scenario.Runner](run);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (ResourceBudgetException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var reason = $"Scenario did not finish ({ex.GetType().Name}: {ex.Message}); partial histories retained.";
                Console.WriteLine($"  {scenario.Id} {environment.Provider}: {reason}");
                File.WriteAllText(bundle.Resolve($"logs/{environment.Provider}-{scenario.Id}-error.txt"), ex.ToString());
                await RecordAsync(CaseResult.Incomplete(scenario.Id, environment.Provider, "verify", reason));
            }
        }

        async Task<CaseResult> RecordAsync(CaseResult result)
        {
            var trials = environment.TakeTrials();
            result = await LedgerValidation.ApplyAsync(result, trials, bundle, ct);
            // Results are recorded one after another, so the time since the previous one is the time this one took.
            var recorded = System.Diagnostics.Stopwatch.GetTimestamp();
            result.Metrics["wall_seconds"] = new(
                (recorded - lastRecorded) / (double)System.Diagnostics.Stopwatch.Frequency,
                "seconds",
                Reason: "Time from the previous recorded result to this one, its setup, trial and ledger checks included."
            );
            lastRecorded = recorded;
            // A measured drain sets the pace the liveness deadline of later waits allows.
            if (
                result is { Phase: "measure", Status: "PASS" }
                && result.Metrics.GetValueOrDefault("backlog_drain_rate")?.Value is { } drain
            )
            {
                environment.DrainRate = Math.Min(environment.DrainRate ?? drain, drain);
            }
            emit(result);
            // A trial that passed, or missed only its rate, leaves nothing to inspect: dropping its schema keeps later
            // trials on a database holding their own rows only. A failure keeps its schema, and so does a failed drop,
            // which the database's own cleanup removes.
            if (result.Status == "PASS")
            {
                foreach (var trial in trials)
                {
                    try
                    {
                        await trial.DropAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Console.WriteLine($"  {result.Id} {result.Provider}: schema drop failed ({ex.GetType().Name}: {ex.Message}).");
                    }
                }
            }
            return result;
        }
    }

    /// <summary>Why <paramref name="scenario"/> does not run on <paramref name="provider"/>, or null when it does.</summary>
    public static string? Unwritten(Scenario scenario, string provider) =>
        scenario.Skip.TryGetValue(provider, out var skipped) ? skipped
        : scenario.Runner is "rate-ladder" or "overload" && !scenario.Rates.ContainsKey(provider)
            ? $"The scenario writes no rate for {provider}."
        : scenario.Runner == "competitive-parity" && (!scenario.Rates.ContainsKey(provider) || !scenario.Jobs.ContainsKey(provider))
            ? $"The scenario writes no competitive-parity workload for {provider}."
        : scenario.Runner is "drain" or "chaos" or "node-stop" or "mass-orphan" or "cross-node-stamps"
        && !scenario.Jobs.ContainsKey(provider)
            ? $"The scenario writes no cohort for {provider}."
        : null;

    /// <summary>
    /// Runs the trials <see cref="Next"/> asks for until the ladder has its answer. The rate a headline holds against its
    /// written one is this machine's pace, which the ladders after it start from.
    /// </summary>
    private static async Task RateLadderAsync(ScenarioRun run)
    {
        List<CaseResult> trials = [];
        while (Next(run.Plan, run.Scenario, run.Provider, trials, run.Environment.Pace) is var (phase, rate))
        {
            var seconds = phase == "confirm" ? run.Plan.Suite.ConfirmSeconds : Window(run.Plan, run.Scenario);
            trials.Add(
                await run.Record(await LoadTrial.RunAsync(run.Plan, run.Environment, run.Bundle, Spec(run, phase, rate, seconds), run.Ct))
            );
        }
        if (run.Scenario.Headline is not null && trials.Where(Held).Select(t => t.Metrics["offered_rate"].Value).Max() is { } held)
        {
            run.Environment.Pace = Math.Min(run.Environment.Pace, held / run.Scenario.Rates[run.Provider][0]);
        }
    }

    private static async Task DrainAsync(ScenarioRun run) =>
        await run.Record(
            await LoadTrial.RunAsync(
                run.Plan,
                run.Environment,
                run.Bundle,
                Spec(run, "measure", 0, 0) with
                {
                    Mode = LoadMode.Cohort,
                    Segments = [],
                    Cohort = run.Scenario.Jobs[run.Provider],
                    WarmupSeconds = 0,
                    HoldSnapshot = run.Scenario.SettingIsTrue("hold_snapshot", run.Provider),
                },
                run.Ct
            )
        );

    /// <summary>
    /// Doubles the written rate until it misses, which shows what these workers complete at most, then offers a tenth of that
    /// through a warmup, three times it for a sixth of the window, and the tenth again. Three times and a sixth leave room for
    /// workers that run at half or twice the speed they showed: the backlog still grows, and still has the time to fall.
    /// </summary>
    private static async Task OverloadAsync(ScenarioRun run)
    {
        var (plan, scenario) = (run.Plan, run.Scenario);
        CaseResult trial;
        double rate = scenario.Rates[run.Provider][0];
        do
        {
            trial = await run.Record(
                await LoadTrial.RunAsync(plan, run.Environment, run.Bundle, Spec(run, "capacity", rate, plan.Suite.WindowSeconds), run.Ct)
            );
            rate *= 2;
        } while (Held(trial));
        if (Verdicts.RateOutcome(trial) != "missed")
        {
            return;
        }
        var capacity = trial.Metrics["window_completed_rate"].Value ?? 0;
        var seconds = Window(plan, scenario);
        var (quiet, overload) = (Math.Max(1, capacity / 10), Math.Max(3, 3 * capacity));
        await run.Record(
            await LoadTrial.RunAsync(
                plan,
                run.Environment,
                run.Bundle,
                Spec(run, "measure", quiet, seconds) with
                {
                    Segments = [new(plan.Suite.WarmupSeconds, quiet), new(seconds / 6, overload), new(seconds - seconds / 6, quiet)],
                    OverloadRate = overload,
                },
                run.Ct
            )
        );
    }

    private static bool Held(CaseResult result) => Verdicts.RateOutcome(result) == "held";

    private static async Task RepeatAsync(ScenarioRun run, Func<int, Task<CaseResult>> trial)
    {
        for (var repetition = 1; repetition <= Repetitions(run.Plan, run.Scenario); repetition++)
        {
            await run.Record(await trial(repetition));
        }
    }

    /// <summary>The measured trial of <paramref name="run"/>'s scenario at <paramref name="rate"/>, for its database.</summary>
    private static LoadSpec Spec(ScenarioRun run, string phase, double rate, int seconds)
    {
        var (plan, scenario, provider) = (run.Plan, run.Scenario, run.Provider);
        var background = (int)(scenario.SettingOrNull("background", provider) ?? 0);
        // Built once a trial, so an arrival picks its lane without formatting a name.
        string?[] lanes = scenario.Lanes > 0 ? [.. Enumerable.Range(0, scenario.Lanes).Select(scenario.LaneAt)] : [scenario.Lane];
        return new(
            scenario.Id,
            phase,
            1,
            rate,
            scenario.AdmissionOnly ? LoadMode.Admission : LoadMode.Stream,
            [new(plan.Suite.WarmupSeconds + seconds, rate)],
            0,
            plan.Suite.WarmupSeconds,
            seconds,
            Calls(plan, scenario, provider),
            scenario.JobsPerCall,
            scenario.Workers[provider],
            scenario.Executors,
            scenario.Namespaces[provider],
            scenario.P99Ms ?? plan.Policy("measurement", "default_p99_ms"),
            i => scenario.WorkAt(i, plan.Seed),
            i => lanes[i % lanes.Length],
            scenario.ConcurrencyKey,
            scenario.NeedsEffectService,
            scenario.CrossNamespace,
            scenario.SettingOrNull("queries_per_second", provider) ?? 0,
            scenario.Work.Count == 1 ? scenario.Work[0].PayloadBytes : null,
            0,
            background > 0
                ? (jobs, state, resources, ct) =>
                    StorageCases.PrepareBackgroundAsync(plan, scenario, state, jobs, resources, background, ct)
                : null,
            background > 0 ? (state, population, ct) => StorageCases.CheckBackgroundAsync(state, scenario, population, ct) : null,
            scenario.PausesJobs,
            StorageLimit: scenario.SettingOrNull("storage_limit", provider)
        );
    }
}

namespace Acta.Verify;

/// <summary>
/// Checks that every planned scenario produced the results its runner owes on each database: each ladder ran
/// until it had its answer, a drain was measured, every fault repetition ran, and every measured trial ran the
/// topology its file writes. A result that is missing becomes a reconcile row, so a run never passes by omission.
/// </summary>
public static class CoveragePolicy
{
    public static CaseResult[] Missing(RunPlan plan, string provider, IEnumerable<CaseResult> results)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var rows = results.Where(r => r.Provider == provider && r.Phase != "reconcile").ToArray();
        List<CaseResult> missing = [];
        foreach (var scenario in plan.Scenarios)
        {
            var trials = rows.Where(r => r.Id == scenario.Id).ToArray();
            if (trials.Length == 0)
            {
                Add("No result for the planned scenario.");
                continue;
            }
            if (trials.All(r => r.Status == "NOT_APPLICABLE"))
            {
                if (ScenarioRunner.Unwritten(scenario, provider) is null)
                {
                    Add("The scenario did not run, and its file writes no reason it skips this database.");
                }
                continue;
            }
            if (ScenarioRunner.Unwritten(scenario, provider) is not null)
            {
                continue;
            }
            switch (scenario.Runner)
            {
                case "rate-ladder":
                    if (ScenarioRunner.Next(plan, scenario, provider, trials) is var (phase, rate))
                    {
                        Add($"The ladder stopped before its {phase} trial at {rate}/s.");
                    }
                    else if (scenario.SettingOrNull("storage_limit", provider) is { } limit)
                    {
                        if (trials.All(r => Verdicts.RateOutcome(r) == "missed"))
                        {
                            Add("No rate held, so no trial was judged by the scenario's storage limit.");
                        }
                        // A trial that held its rate and passed owes a growth that was read and is within the limit.
                        else if (
                            trials.Any(r =>
                                Verdicts.RateOutcome(r) == "held" && !(r.Metrics.GetValueOrDefault("storage_growth")?.Value <= limit)
                            )
                        )
                        {
                            Add("A trial held its rate and passed with no storage growth within the scenario's limit on record.");
                        }
                    }
                    if (trials.FirstOrDefault(r => Verdicts.RateOutcome(r) == "harness error") is { } stopped)
                    {
                        Add($"The ladder stopped on a harness error at {stopped.Metrics.GetValueOrDefault("offered_rate")?.Value ?? 0}/s.");
                    }
                    break;
                case "drain":
                    if (trials.FirstOrDefault(r => r.Phase == "measure") is not { } drain)
                    {
                        Add("The drain has no result.");
                    }
                    else if (Verdicts.RateOutcome(drain) is not "held" and var outcome)
                    {
                        Add($"The drain did not qualify: {outcome}.");
                    }
                    break;
                case "overload":
                    if (!trials.Any(r => r.Phase == "measure"))
                    {
                        Add("The overload trial has no result.");
                    }
                    break;
                case "competitive-parity":
                    foreach (var expectedPhase in CompetitiveParityCase.ExpectedPhases(scenario, provider))
                    {
                        if (!trials.Any(r => r.Phase == expectedPhase))
                        {
                            Add($"Competitive parity sub-benchmark '{expectedPhase}' has no result.");
                        }
                    }
                    break;
                case "chaos":
                    var kills = scenario.Setting("busy_kills", provider);
                    var jobs = scenario.Jobs[provider];
                    if (
                        !trials.Any(r =>
                            r.Metrics.GetValueOrDefault("observed_busy_kills")?.Value >= kills
                            && r.Metrics.GetValueOrDefault("kills_with_reclaim")?.Value >= kills
                            && r.Metrics.GetValueOrDefault("acknowledged_roots")?.Value == jobs
                        )
                    )
                    {
                        Add($"Chaos did not show {kills} busy kills with reclaim over all {jobs} acknowledged jobs.");
                    }
                    break;
            }
            if (scenario.Group == "faults")
            {
                for (var repetition = 1; repetition <= ScenarioRunner.Repetitions(plan, scenario); repetition++)
                {
                    if (!trials.Any(r => r.Repetition == repetition))
                    {
                        Add($"Repetition {repetition} has no result.");
                    }
                }
            }
            foreach (var trial in trials.Where(r => r.Phase is "measure" or "confirm"))
            {
                if (Topology(scenario, provider, trial) is { } wrong)
                {
                    Add($"{trial.Phase} trial {trial.Repetition} ran {wrong}.");
                }
            }

            void Add(string reason) => missing.Add(CaseResult.Incomplete(scenario.Id, provider, "reconcile", reason));
        }
        return [.. missing];
    }

    /// <summary>What a measured trial ran that its file does not write, or null when its topology matches.</summary>
    private static string? Topology(Scenario scenario, string provider, CaseResult trial)
    {
        double? Metric(string name) => trial.Metrics.GetValueOrDefault(name)?.Value;
        return Metric("worker_processes") != scenario.Workers[provider]
                ? $"{Metric("worker_processes")} workers, not {scenario.Workers[provider]}"
            : Metric("namespace_count") != scenario.Namespaces[provider]
                ? $"{Metric("namespace_count")} namespaces, not {scenario.Namespaces[provider]}"
            : scenario.Executors is { } executors && Metric("executors_per_worker") != executors
                ? $"{Metric("executors_per_worker")} executors per worker, not {executors}"
            : Metric("batch_size") != scenario.JobsPerCall ? $"{Metric("batch_size")} jobs per call, not {scenario.JobsPerCall}"
            : null;
    }
}

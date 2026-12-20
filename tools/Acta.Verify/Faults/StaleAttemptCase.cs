using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

internal static class StaleAttemptCase
{
    public static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        CancellationToken ct,
        int repetition = 1
    )
    {
        var tag = $"{environment.Provider}-{scenario.Id}-{repetition}";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));
        using var effects = new EffectService(bundle.Resolve($"repro/state/{tag}/effects.db"));
        await effects.StartAsync(ct);
        using var host = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
        var jobs = host.Services.GetRequiredService<IJobs>();
        using var original = OwnedWorker.Start(state, effects);
        await original.ReadyAsync(ct);
        var input = new WorkInput("root", Boundary: "claim");
        var root = await jobs.EnqueueAsync(
            new EnqueueJobRequest("verify", "work", JobPayload.Json(input, WorkJson.Default.WorkInput), IdempotencyKey: input.Key),
            ct
        );
        var pid = await effects.WaitBarrierAsync("claim", TimeSpan.FromSeconds(plan.Deadline(1, 0, state.DrainRate)), ct);
        if (pid != original.Id)
        {
            return CaseResult.Incomplete(scenario.Id, environment.Provider, "fault", "Busy worker boundary was not observed.");
        }
        var claim = await jobs.GetAsync(root, ct);
        if (claim?.Status != JobStatus.Executing || claim.LeasedByWorkerId is not int owner)
        {
            return CaseResult.Incomplete(scenario.Id, environment.Provider, "fault", "No live lease observed at the pause barrier.");
        }
        original.Pause();
        var reader = new DurableReader(state);
        DurableRow settled;
        try
        {
            using var replacement = OwnedWorker.Start(state, effects);
            await replacement.ReadyAsync(ct);
            await FaultCaseRunner.WaitAsync(
                async () => (await jobs.GetAsync(root, ct)) is { Status: JobStatus.Succeeded, ExecutionNumber: > 1 },
                plan.Deadline(1, original.Settings!.LeaseSeconds, state.DrainRate),
                ct
            );
            settled = (await reader.ReadAsync([root.JobId], ct)).Single();
            await effects.ReleaseAsync(ct);
        }
        finally
        {
            original.Resume();
        }
        if (await effects.WaitBarrierAsync("claim-returned", TimeSpan.FromSeconds(plan.Deadline(1, 0, state.DrainRate)), ct) != original.Id)
        {
            return CaseResult.Incomplete(
                scenario.Id,
                environment.Provider,
                "fault",
                "The stale attempt never returned a result to complete."
            );
        }
        // Only the worker that held the stale attempt is left, and it finishes its jobs in the order they end, so once it
        // has finished one that started later, it has sent the stale completion too.
        var later = new WorkInput("later");
        var next = await jobs.EnqueueAsync(
            new EnqueueJobRequest("verify", "work", JobPayload.Json(later, WorkJson.Default.WorkInput), IdempotencyKey: later.Key),
            ct
        );
        await FaultCaseRunner.WaitAsync(
            async () => (await jobs.GetAsync(next, ct))?.Status.IsFinished == true,
            plan.Deadline(1, original.Settings!.LeaseSeconds, state.DrainRate),
            ct
        );
        var expected = WorkloadModel.Expected([input, later]);
        var actual = await reader.OutcomesAsync(ct);
        var checks = OutcomeCheck.Reconcile(expected, actual).ToList();
        var evidence = await reader.AttemptEvidenceAsync([root.JobId], ct);
        checks.Add(evidence.Account(new(root.JobId, claim.ExecutionNumber, owner), settled, kill: null, requireReclaim: true));
        checks.Add(
            new(
                "stale-result-rejected",
                input.Key,
                (await reader.ReadAsync([root.JobId], ct)).Single() == settled,
                "The late completion left the settled row as it was, the instant it was last written included."
            )
        );
        bundle.Write($"histories/{tag}-checks.json", checks.ToArray(), VerifyJson.Default.CheckArray);
        var passed = checks.All(c => c.Passed);
        return new(
            scenario.Id,
            environment.Provider,
            "fault",
            repetition,
            passed ? "PASS" : "FAIL",
            passed ? null : "Stale authoritative settlement check failed.",
            passed ? "PASS" : "FAIL",
            passed ? "PASS" : "UNVERIFIED",
            "COMPLETE",
            "NOT_MEASURED",
            [],
            [$"histories/{tag}-checks.json", .. bundle.WriteRows(tag, passed, expected, actual)],
            Instrumented: true
        );
    }
}

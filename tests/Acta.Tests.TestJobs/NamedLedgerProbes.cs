using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>
/// Handlers that make the engine store what it writes for them on a named ledger. None writes a ref of its own into
/// anything it stores, so every ref a spec finds in a row is one the engine wrote.
/// </summary>
public static class NamedLedgerProbes
{
    /// <summary>What each probe run was handed, by its job id: its own ref, its child's handle's, and its alert's.</summary>
    public static readonly ConcurrentDictionary<long, (JobRef Own, JobRef Child, AlertRef Alert)> Handed = new();

    /// <summary>Raises an alert and resolves it by its key, starts a child, and resets its state as its last action.</summary>
    [Job("named-ledger-probe")]
    public static async Task Probe(JobContext ctx, CancellationToken ct)
    {
        var alert = await ctx.AlertAsync(
            "Probe alert",
            "The probe raised it.",
            AlertSeverityCode.Warning,
            deduplicationKey: "probe",
            ct: ct
        );
        await ctx.ResolveAlertAsync("probe", ct);
        var child = await ctx.EnqueueChildAsync("child", new ChildEcho(1), ct: ct);
        Handed[ctx.JobId] = (ctx.JobRef, child.JobRef, alert);
        await ctx.ResetStateAsync(ct);
    }

    /// <summary>Leaves what a handler's ordinary writes store: a step, a variable, progress and a note.</summary>
    [Job("named-ledger-writes")]
    public static async Task Writes(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync("charge", (_, _) => Task.CompletedTask, ct);
        await ctx.SetVariableAsync("ran", true, ct);
        await ctx.SetProgressAsync(true, ct);
        await ctx.NoteAsync("wrote", ct);
    }

    /// <summary>Calls a child that fails for good, and fails with its outcome.</summary>
    [Job("named-ledger-failed-call", MaxAttempts = 1)]
    public static async Task FailedCall(JobContext ctx, CancellationToken ct) =>
        (await ctx.CallChildAsync("doomed", TestJobsManifest.JobChildFail(), ct)).ThrowIfFailed();

    /// <summary>A schedule whose every occurrence is a root of its own, so a manual trigger mints the root's ref.</summary>
    [Job("named-ledger-scheduled", ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]
    [Schedule("daily", Cron.Daily)]
    public static Task Scheduled(CancellationToken ct) => Task.CompletedTask;
}

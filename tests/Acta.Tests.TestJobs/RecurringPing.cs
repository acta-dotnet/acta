using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

public readonly record struct RecurringPing;

public readonly record struct RecurringPingUnderSkip;

public sealed record RecurringPingResult(int Sequence);

/// <summary>
/// Recurring test job: one declared schedule, audit on, and a result per fire. Observation state is keyed
/// by namespace so the SqlServer and Pg conformance specs (distinct namespaces) never collide when run in parallel.
/// </summary>
public static class RecurringPingHandler
{
    // namespace -> the names of the TriggeringSchedules seen on each fire, in order.
    public static readonly ConcurrentDictionary<string, List<IReadOnlyList<string>>> Triggers = new(StringComparer.Ordinal);

    // namespace -> fail every fire whose 1-based sequence is <= this value (drives the failure-budget specs).
    public static readonly ConcurrentDictionary<string, int> FailWhileSequenceAtMost = new(StringComparer.Ordinal);

    // namespace -> the handler calls ctx.CancelAsync on the fire whose 1-based sequence equals this
    // value (drives the recurring handler-control spec: a deliberate cancel stops the whole slot).
    public static readonly ConcurrentDictionary<string, int> CancelOnSequence = new(StringComparer.Ordinal);

    // namespace -> the handler calls ctx.PauseAsync on the fire whose 1-based sequence equals this value (drives the
    // recurring handler-control spec: a deliberate pause holds the slot with its firing outstanding).
    public static readonly ConcurrentDictionary<string, int> PauseOnSequence = new(StringComparer.Ordinal);

    // namespace -> runs once inside the next fire, while the slot is Executing (drives the retire-mid-fire spec).
    public static readonly ConcurrentDictionary<string, Func<Task>> DuringNextFire = new(StringComparer.Ordinal);

    public static void Reset(string jobNamespace)
    {
        Triggers[jobNamespace] = [];
        FailWhileSequenceAtMost.TryRemove(jobNamespace, out _);
        CancelOnSequence.TryRemove(jobNamespace, out _);
        PauseOnSequence.TryRemove(jobNamespace, out _);
        DuringNextFire.TryRemove(jobNamespace, out _);
    }

    public static IReadOnlyList<IReadOnlyList<string>> TriggersFor(string jobNamespace) =>
        Triggers.TryGetValue(jobNamespace, out var list) ? list : Array.Empty<IReadOnlyList<string>>();

    [Job("recurring-ping", EventRecording = EventRecording.Audit, MaxAttempts = 2, ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("every-5-minutes", "*/5 * * * *")]
    public static async Task<RecurringPingResult> Run(RecurringPing input, JobContext ctx, CancellationToken ct)
    {
        var list = Triggers.GetOrAdd(ctx.JobNamespace, _ => []);
        int sequence;
        lock (list)
        {
            list.Add([.. ctx.TriggeringSchedules.Select(s => s.ScheduleName)]);
            sequence = list.Count;
        }

        if (DuringNextFire.TryRemove(ctx.JobNamespace, out var during))
        {
            await during();
        }

        if (FailWhileSequenceAtMost.TryGetValue(ctx.JobNamespace, out var failUntil) && sequence <= failUntil)
        {
            throw new InvalidOperationException($"forced recurring failure on sequence {sequence}");
        }

        if (CancelOnSequence.TryGetValue(ctx.JobNamespace, out var cancelAt) && sequence == cancelAt)
        {
            await ctx.CancelAsync($"recurring slot stopped by handler on sequence {sequence}");
        }

        if (PauseOnSequence.TryGetValue(ctx.JobNamespace, out var pauseAt) && sequence == pauseAt)
        {
            await ctx.PauseAsync($"recurring slot held by handler on sequence {sequence}");
        }

        return new RecurringPingResult(sequence);
    }

    /// <summary>The same job on a schedule that names <see cref="MisfireStrategy.Skip"/>, for the facts about the skip.</summary>
    [Job("recurring-ping-skip", EventRecording = EventRecording.Audit, MaxAttempts = 2, ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("every-5-minutes", "*/5 * * * *", MisfireStrategy = MisfireStrategy.Skip)]
    public static Task<RecurringPingResult> RunUnderSkip(RecurringPingUnderSkip input, JobContext ctx, CancellationToken ct) =>
        Run(default, ctx, ct);
}

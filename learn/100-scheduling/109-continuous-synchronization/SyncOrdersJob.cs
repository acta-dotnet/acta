namespace Acta.Learn.ContinuousSynchronization;

/// <summary>
/// One permanent job keeps the local orders current. The schedule fires it every five seconds; a firing applies at
/// most one batch of <see cref="BatchSize"/> changes and returns, so the job sits Idle between firings and no thread
/// loops. The watermark, the id of the last shop change applied, is the job's own durable variable: Acta carries it
/// across firings, retries, and workers, and the handler reads it at the top of every execution, so an attempt that
/// dies after a batch is continued at the next batch by whichever worker runs the job next.
/// </summary>
public sealed class SyncOrdersJob(ShopFeed shop, OrderStore store, CrashSignal crash)
{
    public const int BatchSize = 40;

    // learn: 1. Fire the job on a schedule
    // The schedule fires the one permanent job every five seconds. A firing does one bounded batch and returns, so
    // between firings the job is `Idle` and holds no thread. A late firing has nothing to add, because the next one
    // reads the watermark, so the schedule names `Skip` for the firings that came due while no worker ran.
    [Job(
        "sync-orders",
        ScheduledDelivery = ScheduledDelivery.Permanent,
        MaxAttempts = 3,
        Backoff = "2s",
        EventRecording = EventRecording.Audit
    )]
    [Schedule("every-5s", "PT5S", MisfireStrategy = MisfireStrategy.Skip)]
    // learn: end
    public async Task Sync(JobContext ctx, CancellationToken ct)
    {
        // learn: 2. Read the watermark and ask for what changed after it
        // The call to the service is a bare line on purpose: a read is safe to repeat, and on a permanent job a step
        // would answer from an earlier firing's record. A firing that finds nothing returns; the next one comes on
        // schedule.
        var watermark = await ctx.GetVariableOrDefaultAsync("watermark", 0L);
        var changes = await shop.ChangesAfterAsync(watermark, BatchSize, ct);
        if (changes.Count == 0)
        {
            Console.WriteLine($"[sync-orders] execution {ctx.ExecutionNumber}: up to date at change {watermark}");
            return;
        }
        // learn: end

        // learn: 4. Save the work first and the watermark after
        // The orders land first and the watermark after them: an attempt that dies between the two replays one batch,
        // which the upsert absorbs; the other order would skip one.
        await store.ApplyAsync(changes, ct);
        var head = changes[^1].ChangeId;
        await ctx.SetVariableAsync("watermark", head);
        // learn: end
        Console.WriteLine($"[sync-orders] execution {ctx.ExecutionNumber}: {changes.Count} changes applied, watermark {head}");
        // The lab's switch for killing the worker after a batch; a job of your own has no such line.
        await crash.AfterBatchAsync(head, ct);
    }
}

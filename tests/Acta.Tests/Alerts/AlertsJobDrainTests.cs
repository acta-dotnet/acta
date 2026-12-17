using Acta.Tests.Context;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Alerts;

/// <summary>
/// The generate drain's control flow, at the one seam a conformance spec cannot reach: how many reads
/// a pass issues, in what order the cursor is written, and what a pass leaves behind when it dies
/// mid-drain. The conformance family pins the same behavior against real databases; these facts pin
/// the loop's own decisions, where a store double can count calls and fail a chosen one.
/// </summary>
public sealed class AlertsJobDrainTests
{
    // Four per batch keeps a whole backlog legible in a fact; the budget is the shipped one, with no cap on
    // batches, except in the facts that are about a bound.
    private static readonly AlertDrainBudget SmallBatches = AlertsJob.DefaultDrain with { BatchSize = 4 };

    [Fact]
    public async Task The_shipped_drain_stops_at_its_time_budget_alone()
    {
        // More batches than any count the drain once stopped at: only the time budget, far from spent here, ends a pass.
        var store = new BacklogAlertStore(backlog: 4 * 100 + 1);
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches).Handle(new CursorRecordingContext(), ct);

        Assert.Equal(4 * 100 + 1, store.Raises);
    }

    [Fact]
    public async Task Idle_pass_reads_once_and_checkpoints_the_horizon_alone()
    {
        var store = new BacklogAlertStore(backlog: 0);
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches).Handle(ctx, ct);

        // One read that came back empty, no second read to confirm what the first already said, and one
        // checkpoint: the id half stays at zero because no event was read, while the instant moves up to
        // the horizon, which is what keeps the next pass from rescanning the history this one looked past.
        Assert.Single(store.Reads);
        Assert.Equal([new AlertsCursor(store.HorizonUtc, 0L, 0L)], ctx.Checkpoints);
    }

    [Fact]
    public async Task Backlog_spanning_batches_drains_in_one_pass_and_checkpoints_after_each()
    {
        var store = new BacklogAlertStore(backlog: 10);
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches).Handle(ctx, ct);

        // Three reads: two full batches and a short one that ends the pass without a fourth read.
        // Each read starts from the batch before it, and each batch checkpointed on its own.
        Assert.Equal([(0L, 4), (4L, 4), (8L, 4)], store.Reads);
        Assert.Equal([4L, 8L, 10L], ctx.CursorWrites);
        Assert.Equal(10, store.Raises);
    }

    [Fact]
    public async Task Short_page_ends_the_pass_on_its_own_last_row()
    {
        // Ten failures, then a horizon forty seconds past them. A page can come back short with rows still beyond
        // it, so the short third page proves nothing about the horizon: the cursor stops on that page's last row.
        var store = new BacklogAlertStore(backlog: 10) { HorizonUtc = BacklogAlertStore.Stamp(50) };
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches).Handle(ctx, ct);

        Assert.Equal(3, store.Reads.Count);
        Assert.Equal([At(4), At(8), At(10)], ctx.Checkpoints);
        Assert.Equal(10, store.Raises);
    }

    [Fact]
    public async Task Empty_read_after_a_short_page_moves_the_instant_to_the_horizon()
    {
        // The next pass's read is the one that decides: it comes back empty, so the instant moves up to the horizon
        // it read behind, at execution 0, and the id stays at the last event read.
        var store = new BacklogAlertStore(backlog: 10) { HorizonUtc = BacklogAlertStore.Stamp(50) };
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches).Handle(ctx, ct);
        await CreateJob(store, SmallBatches).Handle(ctx, ct);

        Assert.Equal(4, store.Reads.Count);
        Assert.Equal([At(4), At(8), At(10), new AlertsCursor(BacklogAlertStore.Stamp(50), 0, 10)], ctx.Checkpoints);
        Assert.Equal(10, store.Raises);
    }

    [Fact]
    public async Task Full_batches_never_checkpoint_past_what_they_read()
    {
        // Every batch came back full, so the pass cannot know the backlog is drained and must not
        // step over anything it has not read, whatever lies behind the horizon.
        var store = new BacklogAlertStore(backlog: 8) { HorizonUtc = BacklogAlertStore.Stamp(50) };
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches with { MaxBatches = 2 }).Handle(ctx, ct);

        Assert.Equal([4L, 8L], ctx.CursorWrites);
        Assert.Equal([BacklogAlertStore.Stamp(4), BacklogAlertStore.Stamp(8)], ctx.InstantWrites);
    }

    [Fact]
    public async Task Batch_cap_ends_the_pass_with_the_backlog_still_above_the_cursor()
    {
        var store = new BacklogAlertStore(backlog: 20);
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;
        var capped = SmallBatches with { MaxBatches = 3 };

        await CreateJob(store, capped).Handle(ctx, ct);

        Assert.Equal(3, store.Reads.Count);
        Assert.Equal([4L, 8L, 12L], ctx.CursorWrites);
        Assert.Equal(12, store.Raises);
    }

    [Fact]
    public async Task Spent_time_budget_ends_the_pass_after_the_batch_it_was_checked_behind()
    {
        var store = new BacklogAlertStore(backlog: 20);
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        await CreateJob(store, SmallBatches with { TimeBudget = TimeSpan.Zero }).Handle(ctx, ct);

        // The budget is spent before the pass begins, and the batch in flight still ran to completion
        // and still checkpointed: the check is between batches, never inside one.
        Assert.Single(store.Reads);
        Assert.Equal([4L], ctx.CursorWrites);
        Assert.Equal(4, store.Raises);
    }

    [Fact]
    public async Task Crash_mid_drain_keeps_every_completed_batch_and_the_next_pass_resumes_behind_it()
    {
        var ctx = new CursorRecordingContext();
        var ct = TestContext.Current.CancellationToken;

        // The third read throws, so two batches committed and checkpointed before the pass died. This
        // is the failure a once-per-pass checkpoint would have thrown away entirely.
        var crashing = new BacklogAlertStore(backlog: 20) { ThrowOnRead = 3 };
        await Assert.ThrowsAsync<TimeoutException>(() => CreateJob(crashing, SmallBatches).Handle(ctx, ct));

        Assert.Equal([4L, 8L], ctx.CursorWrites);
        Assert.Equal(8L, (await ctx.GetVariableAsync<AlertsCursor>(AlertsJob.CursorVariableName)).EventId);

        // The next invocation resumes from that cursor and re-offers nothing below it.
        var recovering = new BacklogAlertStore(backlog: 20);
        await CreateJob(recovering, SmallBatches).Handle(ctx, ct);

        Assert.Equal(8L, recovering.Reads[0].Cursor);
        Assert.Equal(12, recovering.Raises);
        Assert.Equal(20L, (await ctx.GetVariableAsync<AlertsCursor>(AlertsJob.CursorVariableName)).EventId);
    }

    // The position of backlog event eventId, whose stamp and execution number climb with its id.
    private static AlertsCursor At(long eventId) => new(BacklogAlertStore.Stamp(eventId), eventId, eventId);

    private static AlertsJob CreateJob(BacklogAlertStore store, AlertDrainBudget drain)
    {
        var alerts = store.Lifecycle();
        // The clock reads the store's horizon plus the real lag, so every pass's horizon lands exactly on it.
        var clock = new FixedClock(store.HorizonUtc + alerts.SafeHorizonLag);
        return new(alerts, clock, channels: null!, transports: null!, Options.Create(new JobsOptions())) { Drain = drain };
    }

    /// <summary>
    /// Records the cursor values written, in order, which is the only way to tell a per-batch
    /// checkpoint from one write at the end that happens to carry the same final number.
    /// </summary>
    private sealed class CursorRecordingContext : RecordingJobContext
    {
        public List<AlertsCursor> Checkpoints { get; } = [];

        public IEnumerable<long> CursorWrites => Checkpoints.Select(c => c.EventId);

        public IEnumerable<DateTime> InstantWrites => Checkpoints.Select(c => c.CreatedAtUtc);

        private protected override Task SetVariableCoreAsync<T>(string name, T value, CancellationToken ct)
        {
            if (string.Equals(name, AlertsJob.CursorVariableName, StringComparison.Ordinal) && value is AlertsCursor cursor)
            {
                Checkpoints.Add(cursor);
            }

            return base.SetVariableCoreAsync(name, value, ct);
        }
    }

    /// <summary>
    /// A backlog of event ids <c>1..backlog</c> served the way the real query serves them: everything
    /// above the cursor, up to the batch size, in id order. <c>ThrowOnRead</c> fails the read at that
    /// 1-based ordinal, standing in for the pass dying between batches.
    /// </summary>
    private sealed class BacklogAlertStore(int backlog)
    {
        public List<(long Cursor, int BatchSize)> Reads { get; } = [];

        public int Raises { get; private set; }

        public int ThrowOnRead { get; init; }

        /// <summary>
        /// The horizon every pass reads behind, whatever the lag: the backlog's own last stamp unless a fact
        /// sets it later to model history the read never returns. An empty read checkpoints its instant here.
        /// </summary>
        public DateTime HorizonUtc { get; init; } = Stamp(backlog);

        /// <summary>The real alert lifecycle over a session that serves the backlog's reads and counts its raises.</summary>
        public AlertsOperations Lifecycle() => new ScriptedSession(call =>
                call.Stem switch
                {
                    "GetAlertFloor" => Array.Empty<GetAlertFloorRow>(),
                    "ListAlertableEvents" => Read(
                        new AlertsCursor(
                            call.Get(ActaSchema.Sql.AlertCursorUtc),
                            call.Get(ActaSchema.Sql.CursorExecutionNumber),
                            call.Get(ActaSchema.Sql.CursorEventId)
                        ),
                        call.Get(ActaSchema.Sql.AlertBatchSize),
                        call.Get(ActaSchema.Sql.AlertHorizonUtc)
                    ),
                    "RaiseAlert" => new RaiseAlertResponse(++Raises, call.Get(ActaSchema.Sql.SourceExecutionNumber), Guid.Empty),
                    "ResolveAlerts" => null,
                    "ListDeliverableAlerts" => Array.Empty<DeliverableAlert>(),
                    _ => throw new NotSupportedException(call.Stem),
                }
            ).Services().GetRequiredService<AlertsOperations>();

        private AlertableEvent[] Read(AlertsCursor cursor, int batchSize, DateTime horizonUtc)
        {
            Reads.Add((cursor.EventId, batchSize));
            if (Reads.Count == ThrowOnRead)
            {
                throw new TimeoutException("provider timeout");
            }

            // The real read's predicate: behind the horizon, past the (stamp, execution, id) cursor, in that order.
            return Enumerable
                .Range(1, backlog)
                .Select(i => Event(i))
                .Where(e =>
                    e.CreatedAtUtc <= horizonUtc
                    && (e.CreatedAtUtc, e.ExecutionNumber, e.EventId).CompareTo(
                        (cursor.CreatedAtUtc, cursor.ExecutionNumber, cursor.EventId)
                    ) > 0
                )
                .Take(batchSize)
                .ToArray();
        }

        // Stamps climb with ids, one second apart, so the stream orders the same way by any part.
        public static DateTime Stamp(long eventId) => DateTime.UnixEpoch.AddSeconds(eventId);

        // OnFinalFailure plus a terminal transition: one FinalFailure raise per event, with no escalation
        // arm and no resolution arm in play, so the raise count is the projected-event count.
        private static AlertableEvent Event(long eventId) =>
            new(
                eventId,
                Stamp(eventId),
                JobId: 101,
                JobRef: Guid.CreateVersion7(),
                JobName: "probe",
                AlertProfile: AlertProfile.OnFinalFailure,
                AlertChannelName: null,
                EventCode: EventCode.JobFailed,
                ExecutionNumber: eventId,
                EventMessage: "boom",
                DetailsFormatId: JobPayloadFormat.Json.Id,
                Details: EventDetails.Write(("reason", EventReason.UnhandledException)),
                Superseded: false
            );
    }

    private sealed class FixedClock(DateTime nowUtc) : IActaClock
    {
        public ValueTask<DateTime> GetUtcNowAsync(CancellationToken ct) => ValueTask.FromResult(nowUtc);
    }
}

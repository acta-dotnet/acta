using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Alerting;

/// <summary>
/// Conformance for the <c>sys.alerts</c> generate phase's bounded drain: one invocation keeps reading
/// batches until the backlog runs out, the batch cap is reached, or the elapsed budget is spent, and
/// checkpoints its cursor after every completed batch. The backlog is staged as <c>events</c> rows
/// against a seeded definition and job rather than by running thousands of real attempts: the
/// projector reads nothing but those rows and the definition's alert policy, so staging them is the
/// same input at a fraction of the cost - and it is the only way to put more than one production batch
/// above the cursor in a spec. Every failure lands on one incident, so the row's occurrence count is a
/// running total of the events this drain actually projected.
/// </summary>
[ConformanceSpec(
    "alerts-projection.drain",
    "The alerts projector drains a backlog in bounded batches within one invocation",
    Area = "Alerts",
    Contract = "A sys.alerts pass reads batches until one comes back short or a bound is hit, checkpointing after each, and only an empty read moves the cursor to the horizon."
)]
[Deploys("add-numbers")]
public sealed class AlertProjectionDrainSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AlertProjectionDrainSpec>>
{
    // Small enough that a fact reaches the cap in twenty staged events, and shaped so the cap
    // (4 x 3 = 12) lands strictly inside a 20-event backlog: the pass must stop with events left, or
    // "the cap ended the pass" and "the backlog ended the pass" would be the same observation.
    private static readonly AlertDrainBudget CappedDrain = new(BatchSize: 4, MaxBatches: 3, TimeBudget: TimeSpan.FromSeconds(30));

    // The same batch size with the batch cap out of the way and the elapsed budget already spent. Zero
    // is not a stand-in for a wall clock here - it is the budget genuinely being gone by the time the
    // first check happens, which is the one decision the soft bound makes. What it proves is the
    // cooperative half: the batch in flight still completed and still checkpointed.
    private static readonly AlertDrainBudget SpentBudgetDrain = new(BatchSize: 4, MaxBatches: 40, TimeBudget: TimeSpan.Zero);

    // The shipped batch size and cap, with a time budget no runner reaches: the backlog fact is about batches, and the
    // shipped 30 s budget, the one bound a slow runner can hit, would end its pass early on a loaded machine.
    private static readonly AlertDrainBudget ShippedBatches = AlertsJob.DefaultDrain with { TimeBudget = TimeSpan.FromHours(1) };

    private const int StagedBacklog = 20;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "A backlog several batches deep clears in one invocation")]
    public async Task Backlog_larger_than_one_batch_drains_within_a_single_pass()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);

        // Two full production batches and a short third, sized off the shipped constant so raising it
        // keeps this fact spanning batches instead of quietly becoming a single-batch pass.
        var backlog = (AlertsJob.DefaultDrain.BatchSize * 2) + 88;
        var staged = await StageFailureEventsAsync(subject, backlog, ct);

        await RunAlertsAsync(subject.JobId, ShippedBatches, ct);

        // The count is the load-bearing number: one row proves the incident collapsed, and its count
        // proves every staged event was projected by this one invocation, not just the first batch.
        var incident = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKind.FinalFailure, incident.Kind);
        Assert.Equal(backlog, incident.OccurrenceCount);
        Assert.Equal(staged[^1], await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "The batch cap ends the pass at the last completed batch, and the next pass continues")]
    public async Task Batch_cap_ends_the_pass_and_forward_progress_continues()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var staged = await StageFailureEventsAsync(subject, StagedBacklog, ct);
        var cap = CappedDrain.BatchSize * CappedDrain.MaxBatches;

        await RunAlertsAsync(subject.JobId, CappedDrain, ct);

        // Stopped exactly at the cap - not at the backlog's end - with the cursor on the last event of
        // the last completed batch, which is the boundary the next pass has to resume from.
        Assert.Equal(cap, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[cap - 1], await ReadCursorAsync(subject.JobId, ct));

        // Forward progress: the next invocation picks up behind that cursor and finishes the backlog.
        await RunAlertsAsync(subject.JobId, CappedDrain, ct);

        Assert.Equal(StagedBacklog, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[^1], await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "A crash between batches replays only the batch that was in flight")]
    public async Task Cursor_checkpoints_per_batch_so_a_crash_replays_one_batch_without_inflating_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var staged = await StageFailureEventsAsync(subject, StagedBacklog, ct);
        var cap = CappedDrain.BatchSize * CappedDrain.MaxBatches;

        await RunAlertsAsync(subject.JobId, CappedDrain, ct);
        Assert.Equal(cap, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);

        // The staged crash: the last batch's alert writes all committed, then the pass died before the
        // checkpoint that would have covered them. Rewinding the cursor one batch - rather than
        // deleting it, the whole-pass crash AlertProjectionReplaySpec stages - restores exactly that
        // state, and it is the state only a per-batch checkpoint can produce.
        var lastBoundary = staged[cap - CappedDrain.BatchSize - 1];
        await AlertTestOps.RewindAlertsCursorAsync(Services, TestNamespace, NamespaceId, subject.JobId, lastBoundary, ct);

        await RunAlertsAsync(subject.JobId, CappedDrain, ct);

        // The in-flight batch is re-offered and changes nothing: the incident's mark is already at or
        // past every event in it, so those four raises are held. The count lands on the backlog's own
        // size - a replay that re-incremented would read 24 here, four above it.
        Assert.Equal(StagedBacklog, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[^1], await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "A spent time budget ends the pass after the batch in flight, not inside it")]
    public async Task Spent_time_budget_ends_the_pass_after_the_current_batch_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var staged = await StageFailureEventsAsync(subject, StagedBacklog, ct);

        await RunAlertsAsync(subject.JobId, SpentBudgetDrain, ct);

        // One whole batch, then out: the budget was gone before the pass started, and the check still
        // let the batch it was in finish and checkpoint. A budget read mid-batch would have left a
        // partial count, and one read before the first batch would have left nothing at all.
        Assert.Equal(SpentBudgetDrain.BatchSize, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[SpentBudgetDrain.BatchSize - 1], await ReadCursorAsync(subject.JobId, ct));

        await RunAlertsAsync(subject.JobId, SpentBudgetDrain, ct);

        Assert.Equal(SpentBudgetDrain.BatchSize * 2, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[(SpentBudgetDrain.BatchSize * 2) - 1], await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "A page that comes back short with rows still beyond it stops at its last row, and the next pass reads the rest")]
    public async Task Short_page_with_rows_beyond_it_skips_none_of_them()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        // A second behind the horizon, so a jump to the pass's horizon would land past every staged row.
        var stamp = (await AlertTestOps.HorizonOfThisMomentAsync(Services, ct)).AddSeconds(-1);
        var staged = await StageFailureEventsAsync(subject, StagedBacklog, ct, stamp);

        // The seam stands in for a read that loses rows inside its page: the first read hands back only its first two.
        var shortened = ActivatorUtilities.CreateInstance<AlertsOperations>(
            Services,
            ActivatorUtilities.CreateInstance<ListAlertableEventsHandler>(Services, new ShortFirstPageSession(Db, keep: 2))
        );
        await AlertTestOps.RunAlertsJobAsync(
            Services,
            TestNamespace,
            NamespaceId,
            subject.JobId,
            options: null,
            drain: null,
            ct,
            alerts: shortened
        );

        Assert.Equal(2, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[1], await ReadCursorAsync(subject.JobId, ct));

        await RunAlertsAsync(subject.JobId, drain: null, ct);

        Assert.Equal(StagedBacklog, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(staged[^1], await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "An idle pass leaves no rows behind and moves only the cursor instant, up to the horizon")]
    public async Task Idle_invocation_writes_no_alerts_and_no_moving_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);

        var horizonBefore = await AlertTestOps.HorizonOfThisMomentAsync(Services, ct);
        await RunAlertsAsync(subject.JobId, drain: null, ct);

        // The empty first read ends the pass. With nothing alertable, the only write a pass may make is
        // the instant checkpoint at its horizon, which is what keeps the next pass from rescanning the
        // history this one looked past; the id half is never written, because no event was read.
        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(0, await ReadCursorAsync(subject.JobId, ct));
        Assert.Equal(1, await CountVariableAsync(subject.JobId, AlertsJob.CursorVariableName, ct));
        var instant = await AlertTestOps.ReadAlertsCursorInstantAsync(Services, TestNamespace, NamespaceId, subject.JobId, ct);
        Assert.True(instant >= horizonBefore, "an idle pass checkpoints its instant at the horizon");

        await RunAlertsAsync(subject.JobId, drain: null, ct);
        Assert.Equal(0, await ReadCursorAsync(subject.JobId, ct));
        Assert.True(
            await AlertTestOps.ReadAlertsCursorInstantAsync(Services, TestNamespace, NamespaceId, subject.JobId, ct) >= instant,
            "the instant never moves backwards"
        );
    }

    /// <summary>
    /// One definition carrying the <c>OnFinalFailure</c> profile and one job under it. <c>OnFinalFailure</c>
    /// with terminal-failure events is the quietest alerting shape there is: each event emits exactly
    /// one FinalFailure raise onto one incident, with no threshold escalation and no resolution to
    /// reason about, so the incident's occurrence count is a clean tally of projected events. The job
    /// doubles as the cursor's owner, standing in for the namespace's sys.alerts slot.
    /// </summary>
    private async Task<AlertingSubject> SeedAlertingJobAsync(CancellationToken ct)
    {
        var seeder = new ActaTestSeeder(Db);
        var definitionId = await seeder.SeedJobDefinitionAsync(NamespaceId, Unique("drain-probe"), AlertProfile.OnFinalFailure, ct);
        var (jobId, _) = await seeder.SeedJobAsync(NamespaceId, definitionId, ct: ct);
        return new AlertingSubject(definitionId, jobId);
    }

    /// <summary>
    /// <paramref name="count"/> <c>JobFailed</c> rows above the
    /// projector's cursor, returned in the ascending id order the projector will read them in, so a
    /// fact can name the exact event a bound should have stopped on.
    /// </summary>
    private async Task<IReadOnlyList<long>> StageFailureEventsAsync(
        AlertingSubject subject,
        int count,
        CancellationToken ct,
        DateTime? stampUtc = null
    )
    {
        var ids = new List<long>(count);
        var details = EventDetails.Write(("reason", EventReason.UnhandledException));
        for (var i = 0; i < count; i++)
        {
            var id = await StagedEvents.InsertAsync(
                Db,
                new EventEntity
                {
                    EventCode = EventCode.JobFailed,
                    NamespaceId = NamespaceId,
                    EntityCode = EntityKind.Job,
                    EntityId = subject.JobId,
                    LineageRootJobId = subject.JobId,
                    DefinitionId = subject.DefinitionId,
                    ExecutionNumber = i + 1,
                    EventMessage = "staged backlog",
                },
                details,
                ct,
                stampUtc
            );
            ids.Add(id);
        }

        return ids;
    }

    private Task RunAlertsAsync(long cursorOwnerJobId, AlertDrainBudget? drain, CancellationToken ct) =>
        AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, options: null, drain, ct);

    private Task<long> ReadCursorAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.ReadAlertsCursorAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, ct);

    private sealed record AlertingSubject(int DefinitionId, long JobId);

    /// <summary>The real session, except that its first alertable-event read hands back only its first <paramref name="keep"/> rows.</summary>
    private sealed class ShortFirstPageSession(IDbSession inner, int keep) : IDbSession
    {
        private int _keep = keep;

        public DbProvider Provider => inner.Provider;

        public ISqlDialect Dialect => inner.Dialect;

        public string Schema => inner.Schema;

        public string? LedgerName => inner.LedgerName;

        public Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => inner.OpenConnectionAsync(ct);

        public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => inner.BeginStepTransactionAsync(ct);

        public Task CommitStepTransactionAsync(DbTransaction transaction) => inner.CommitStepTransactionAsync(transaction);

        public async Task<T> QueryAsync<T>(
            string stem,
            Action<DbCommand> bind,
            Func<DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken ct
        )
        {
            var result = await inner.QueryAsync(stem, bind, read, ct);
            return
                stem == "ListAlertableEvents"
                && result is IReadOnlyList<AlertableEvent> page
                && Interlocked.Exchange(ref _keep, -1) is >= 0 and var kept
                ? (T)(object)page.Take(kept).ToList()
                : result;
        }

        public Task<IReadOnlyList<T>> ExecuteAsync<T>(
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        ) => inner.ExecuteAsync(command, bind, mapRow, ct);

        public Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
            DbTransaction transaction,
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        ) => inner.ExecuteInTransactionAsync(transaction, command, bind, mapRow, ct);

        public Task<T?> ExecuteSingleAsync<T>(
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        )
            where T : class => inner.ExecuteSingleAsync(command, bind, mapRow, ct);

        public Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) =>
            inner.ExecuteAsync(command, bind, ct);

        public Task<T> RunInTransactionAsync<T>(
            Func<DbTransaction, CancellationToken, Task<T>> action,
            Func<T, bool> commit,
            CancellationToken ct
        ) => inner.RunInTransactionAsync(action, commit, ct);

        public Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            inner.RunWithRetryAsync(action, ct);
    }
}

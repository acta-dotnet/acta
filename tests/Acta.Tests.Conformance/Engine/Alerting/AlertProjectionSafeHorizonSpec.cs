using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Alerting;

/// <summary>
/// Conformance for the safe horizon the <c>sys.alerts</c> projection read stops at. <c>events.id</c> is
/// allocated when the row is inserted, not when its transaction commits, and the alertable insert sits
/// mid-routine with blocking parent-row locks after it - so without a horizon a lower id could commit
/// after a higher one was already read and checkpointed, and nothing would ever read it again. The read
/// therefore offers an event only once its <c>created_at_utc</c>, stamped inside the writing
/// transaction, is older than the horizon.
///
/// <para>The horizon is staged from the database's own clock at both ends: an event is inserted with the
/// column default, so its stamp is the database's, and aging it is the only thing these facts change
/// about it. Withholding is asserted alone and layered under a projected event, because a cursor that
/// stops short only matters when the pass had somewhere to move it to - and "not yet" is only a
/// guarantee if "then" follows.</para>
///
/// <para>The cursor is the position (stamp, execution number, id), never the id alone, because stamp and
/// id can invert: the stamp is set inside the writing transaction and the id at insert, so a slow writer
/// commits a low stamp under a high id. A cursor keyed on id would step over a withheld neighbour with a lower id for good.</para>
/// </summary>
[ConformanceSpec(
    "alerts-projection.safe-horizon",
    "The alerts projector reads behind a safe horizon rather than up to the present",
    Area = "Alerts",
    Contract = "The sys.alerts read offers an event only once its stamp is behind the safe horizon, cursored by (stamp, execution, id) so no uncommitted event is stepped over."
)]
[Deploys("add-numbers")]
public sealed class AlertProjectionSafeHorizonSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AlertProjectionSafeHorizonSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "An event still inside the horizon is not projected and the cursor does not advance")]
    public async Task Event_inside_the_horizon_is_left_for_a_later_pass()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var eventId = await StageFailureEventAsync(subject, executionNumber: 1, ct);

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        // Nothing projected, and - the load-bearing half - both halves of the cursor stay below the
        // event. A pass that checkpointed the present away would leave it permanently behind a cursor
        // that had passed it.
        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));
        Assert.True(await ReadCursorAsync(subject.JobId, ct) < eventId, "the cursor must not step over an event still inside the horizon");
        Assert.True(
            await ReadCursorInstantAsync(subject.JobId, ct) < await StampOfAsync(eventId, ct),
            "the cursor instant must stay below the withheld stamp"
        );
    }

    [Fact(DisplayName = "A withheld event under a lower id than a projected neighbour is still taken once it ages out")]
    public async Task Withheld_event_with_a_lower_id_is_taken_once_it_ages_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var neighbour = await SeedSecondJobAsync(subject, ct);

        // The inversion: the slow writer's row takes the lower id but keeps the later stamp, and the
        // quick writer's is already behind the horizon under the higher id, whichever job the server gave
        // it to. Two jobs, because one job's attempts are serialized and its own events never invert; the
        // inversion is between writers.
        var subjectRow = await StageFailureEventAsync(subject, executionNumber: 1, ct);
        var neighbourRow = await StageFailureEventAsync(neighbour, executionNumber: 1, ct);
        var (slow, quick, quickJobId) =
            subjectRow < neighbourRow ? (subjectRow, neighbourRow, neighbour.JobId) : (neighbourRow, subjectRow, subject.JobId);
        await BackdateToHorizonAsync(quick, ct);
        Assert.True(
            await StampOfAsync(quick, ct) < await StampOfAsync(slow, ct),
            "the staged rows must invert stamp order against id order"
        );

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        // The quick row projects and the cursor's id half is now above the slow row's id. Keyed on id
        // alone, that would have been the end of the slow row.
        Assert.Equal(quickJobId, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).JobId);
        Assert.Equal(quick, await ReadCursorAsync(subject.JobId, ct));

        // Aging lands the slow row exactly on the horizon of the moment, which has to be strictly later
        // than the horizon the last pass checkpointed to: on a millisecond clock that needs a beat.
        await SpecWaits.OutlastAsync(TimeSpan.FromMilliseconds(10), ct);
        await AlertTestOps.AgeEventsPastHorizonAsync(Services, NamespaceId, ct);
        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        var incidents = await ReadAlertsAsync(NamespaceId, ct);
        Assert.Equal(2, incidents.Count);
        Assert.Single(incidents, a => a.JobId == subject.JobId);
        Assert.Equal(slow, await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "An event aged past the horizon projects on the next pass")]
    public async Task Event_aged_past_the_horizon_is_projected()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var eventId = await StageFailureEventAsync(subject, executionNumber: 1, ct);

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);
        Assert.Empty(await ReadAlertsAsync(NamespaceId, ct));

        // Only the stamp moves: the same row, the same id, now old enough that every transaction which
        // could have held a lower id is provably finished.
        await AlertTestOps.AgeEventsPastHorizonAsync(Services, NamespaceId, ct);
        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        var incident = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKind.FinalFailure, incident.Kind);
        Assert.Equal(1, incident.OccurrenceCount);
        Assert.Equal(eventId, await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "A pass projects the aged event and stops its cursor below the one still inside the horizon")]
    public async Task Cursor_stops_below_the_withheld_event_rather_than_at_the_highest_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct);
        var first = await StageFailureEventAsync(subject, executionNumber: 1, ct);
        var second = await StageFailureEventAsync(subject, executionNumber: 2, ct);
        // Layered: the first attempt behind the horizon, the second inside it under the higher id.
        await StagedEvents.AscendingIdsAsync(
            Db,
            await StagedAsync(first, second, ct),
            [await AlertTestOps.HorizonOfThisMomentAsync(Services, ct), await StampOfAsync(second, ct)],
            ct
        );
        var (aged, withheld) = (Math.Min(first, second), Math.Max(first, second));

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        // The production shape, where the pass has both something to project and something to withhold,
        // so the checkpoint is a decision rather than the absence of one. Stopping at the aged id is
        // exactly what keeps the newer event readable: a cursor at the highest id that exists would have
        // stepped over it for good.
        Assert.Equal(1, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(aged, await ReadCursorAsync(subject.JobId, ct));

        // And the withheld event is deferred, not dropped: it projects on the pass after it ages out.
        await AlertTestOps.AgeEventsPastHorizonAsync(Services, NamespaceId, ct);
        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        Assert.Equal(2, Assert.Single(await ReadAlertsAsync(NamespaceId, ct)).OccurrenceCount);
        Assert.Equal(withheld, await ReadCursorAsync(subject.JobId, ct));
    }

    [Fact(DisplayName = "A recovery still inside the horizon holds its failure's alert unsent until the pass that resolves it")]
    public async Task Recovery_inside_the_horizon_holds_the_alert_it_will_resolve()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct, AlertProfile.OnFailure);

        // A failure that healed inside the lag: the failed attempt is behind the horizon and the retry that
        // succeeded is not, so the pass that raises the alert cannot read the success that resolves it yet.
        // The recovery takes the higher id, the shape the fact below inverts.
        var failed = await StageFailureEventAsync(subject, executionNumber: 1, ct, EventCode.JobExecutionFailed);
        var recovered = await StageRecoveryEventAsync(subject, executionNumber: 2, ct);
        await StagedEvents.AscendingIdsAsync(
            Db,
            await StagedAsync(failed, recovered, ct),
            [await AlertTestOps.HorizonOfThisMomentAsync(Services, ct), await StampOfAsync(recovered, ct)],
            ct
        );

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        // Raised and held. Sent here, it would report a retry of a job that had already succeeded.
        var raised = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKind.FirstFailure, raised.Kind);
        Assert.Equal(AlertDeliveryStatus.Pending, raised.DeliveryStatusCode);
        Assert.Null(raised.ResolvedAtUtc);

        await SpecWaits.OutlastAsync(TimeSpan.FromMilliseconds(10), ct);
        await AlertTestOps.AgeEventsPastHorizonAsync(Services, NamespaceId, ct);
        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        // The pass that reaches the recovery resolves the incident, and Suppressed says it was never sent.
        var resolved = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.NotNull(resolved.ResolvedAtUtc);
        Assert.Equal(AlertDeliveryStatus.Suppressed, resolved.DeliveryStatusCode);
    }

    [Fact(DisplayName = "A recovery inside the horizon under a lower id than its failure still holds the failure's alert unsent")]
    public async Task Recovery_under_a_lower_id_still_holds_the_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        var subject = await SeedAlertingJobAsync(ct, AlertProfile.OnFailure);
        var failed = await StageFailureEventAsync(subject, executionNumber: 1, ct, EventCode.JobExecutionFailed);
        var recovered = await StageRecoveryEventAsync(subject, executionNumber: 2, ct);
        await StagedEvents.ReverseIdsAsync(
            Db,
            await StagedAsync(failed, recovered, ct),
            [await AlertTestOps.HorizonOfThisMomentAsync(Services, ct), await StampOfAsync(recovered, ct)],
            ct
        );

        await RunAlertsWithoutAgingAsync(subject.JobId, ct);

        var raised = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertDeliveryStatus.Pending, raised.DeliveryStatusCode);
        Assert.Null(raised.ResolvedAtUtc);
    }

    /// <summary>
    /// One definition carrying the <c>OnFinalFailure</c> profile, unless a fact names another, and one job
    /// under it - the quietest alerting shape there is, so a single terminal-failure event means exactly
    /// one raise. The job doubles as the cursor's owner, standing in for the namespace's sys.alerts slot.
    /// </summary>
    private async Task<AlertingSubject> SeedAlertingJobAsync(CancellationToken ct, AlertProfile profile = AlertProfile.OnFinalFailure)
    {
        var seeder = new ActaTestSeeder(Db);
        var definitionId = await seeder.SeedJobDefinitionAsync(NamespaceId, Unique("horizon-probe"), profile, ct);
        var (jobId, _) = await seeder.SeedJobAsync(NamespaceId, definitionId, ct: ct);
        return new AlertingSubject(definitionId, jobId);
    }

    /// <summary>A second job under the same definition, for a fact that needs two independent writers.</summary>
    private async Task<AlertingSubject> SeedSecondJobAsync(AlertingSubject subject, CancellationToken ct)
    {
        var (jobId, _) = await new ActaTestSeeder(Db).SeedJobAsync(NamespaceId, subject.DefinitionId, ct: ct);
        return subject with { JobId = jobId };
    }

    /// <summary>
    /// One <c>JobFailed</c> row, or the failure a fact names, with <c>created_at_utc</c> left to the
    /// column default so the stamp is the database's own clock rather than this process's.
    /// </summary>
    private Task<long> StageFailureEventAsync(
        AlertingSubject subject,
        int executionNumber,
        CancellationToken ct,
        EventCode eventCode = EventCode.JobFailed
    ) =>
        StagedEvents.InsertAsync(
            Db,
            new EventEntity
            {
                EventCode = eventCode,
                NamespaceId = NamespaceId,
                EntityCode = EntityKind.Job,
                EntityId = subject.JobId,
                LineageRootJobId = subject.JobId,
                DefinitionId = subject.DefinitionId,
                ExecutionNumber = executionNumber,
                EventMessage = "staged for the horizon",
            },
            EventDetails.Write(("reason", EventReason.UnhandledException)),
            ct
        );

    /// <summary>A retry's <c>JobExecutionSucceeded</c> row, stamped as a failure row is, which resolves its job's alerts.</summary>
    private Task<long> StageRecoveryEventAsync(AlertingSubject subject, int executionNumber, CancellationToken ct) =>
        StagedEvents.InsertAsync(
            Db,
            new EventEntity
            {
                EventCode = EventCode.JobExecutionSucceeded,
                NamespaceId = NamespaceId,
                EntityCode = EntityKind.Job,
                EntityId = subject.JobId,
                LineageRootJobId = subject.JobId,
                DefinitionId = subject.DefinitionId,
                ExecutionNumber = executionNumber,
            },
            details: null,
            ct
        );

    // The one driver in the suite that does NOT age events first: this spec is the horizon's own, so
    // the shared helper's convenience would erase exactly what is under test.
    private Task RunAlertsWithoutAgingAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.RunAlertsJobAsync(
            Services,
            TestNamespace,
            NamespaceId,
            cursorOwnerJobId,
            options: null,
            drain: null,
            ct,
            ageEventsPastHorizon: false
        );

    private Task<long> ReadCursorAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.ReadAlertsCursorAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, ct);

    private Task<DateTime> ReadCursorInstantAsync(long cursorOwnerJobId, CancellationToken ct) =>
        AlertTestOps.ReadAlertsCursorInstantAsync(Services, TestNamespace, NamespaceId, cursorOwnerJobId, ct);

    // Scope reads to this fact's namespace so pk_events seeks inside it.
    private async Task<DateTime> StampOfAsync(long eventId, CancellationToken ct) =>
        DateTime.SpecifyKind(
            Assert
                .Single(await Db.From<EventEntity>().Where(e => e.NamespaceId == NamespaceId && e.Id == eventId).ToListAsync(ct))
                .CreatedAtUtc,
            DateTimeKind.Utc
        );

    /// <summary>Two staged rows of one job in the order their attempts ran.</summary>
    private async Task<List<EventEntity>> StagedAsync(long first, long second, CancellationToken ct) =>
        (await Db.From<EventEntity>().Where(e => e.NamespaceId == NamespaceId && (e.Id == first || e.Id == second)).ToListAsync(ct))
            .OrderBy(e => e.ExecutionNumber)
            .ToList();

    /// <summary>
    /// Ages one row to the horizon of this moment and leaves every other row where it is, which is how a
    /// fact stages a projected row beside a withheld one that was inserted earlier.
    /// </summary>
    private async Task BackdateToHorizonAsync(long eventId, CancellationToken ct)
    {
        var aged = await AlertTestOps.HorizonOfThisMomentAsync(Services, ct);
        var current = Assert.Single(
            await Db.From<EventEntity>().Where(e => e.NamespaceId == NamespaceId && e.Id == eventId).ToListAsync(ct)
        );
        await Db.From<EventEntity>()
            .Where(e =>
                e.NamespaceId == NamespaceId && e.WorkerId == current.WorkerId && e.CreatedAtUtc == current.CreatedAtUtc && e.Id == eventId
            )
            .UpdateOnlyAsync(() => new EventEntity { CreatedAtUtc = aged }, ct);
    }

    private sealed record AlertingSubject(int DefinitionId, long JobId);
}

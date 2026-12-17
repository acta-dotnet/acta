using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Alerts;

/// <summary>Conformance for the <c>sys.alerts</c> generate read: which finished attempts it offers, and the cursor and horizon that bound it.</summary>
[ConformanceSpec(
    "list-alertable-events.cursor-and-horizon",
    "The alertable-event read walks a (stamp, execution, id) cursor to the horizon",
    Area = "Alerts",
    Contract = "ListAlertableEvents reads a namespace's alertable finished attempts after the (stamp, execution, id) cursor and at or before the horizon, in that order."
)]
public sealed class ListAlertableEventsSpec : ActaStorageTestBase<ConformanceFixture>
{
    /// <summary>The instant every stamp is staged from, so the cursor and the horizon are exact inputs rather than clock reads.</summary>
    private static readonly DateTime T0 = new(2021, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = T0.AddDays(-1);
    private static readonly DateTime Horizon = T0.AddMinutes(1);

    private int DefId;
    private long JobIdValue;
    private Guid JobRefValue;

    protected override async ValueTask AfterInitializeAsync()
    {
        await base.AfterInitializeAsync();
        var ct = TestContext.Current.CancellationToken;
        DefId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "alertable-def", AlertProfile.OnFailure, ct);
        (JobIdValue, JobRefValue) = await Seeder.SeedJobAsync(TestNamespaceId, DefId, ct: ct);
    }

    [Fact(
        DisplayName = "Only the namespace's alert-relevant attempts are read: failed, orphaned, terminally failed, and a retry's success"
    )]
    public async Task Only_alertable_finished_attempts_are_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var otherNamespaceId = await Seeder.SeedJobNamespaceAsync(Unique("other-ns"), ct: ct);

        // A definition whose profile raises no automatic alert leaves nothing for the pass to project.
        var silentDefId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "silent-def", AlertProfile.None, ct);
        await StageAsync(EventCode.JobFailed, EventReason.UnhandledException, Ms(13), ct, definitionId: silentDefId);

        long[] alertable =
        [
            await StageAsync(EventCode.JobFailed, EventReason.NonRetryableException, T0, ct),
            await StageAsync(EventCode.JobExecutionFailed, EventReason.UnhandledException, Ms(1), ct),
            await StageAsync(EventCode.JobExecutionOrphaned, EventReason.LeaseExpired, Ms(2), ct),
            await StageAsync(EventCode.JobExecutionFailed, EventReason.ExecutionTimeout, Ms(3), ct),
            await StageAsync(EventCode.JobExecutionOrphaned, EventReason.LeaseExpired, Ms(4), ct),
            await StageAsync(EventCode.JobExecutionSucceeded, null, Ms(5), ct, executionNumber: 2),
        ];

        // A first attempt's success follows no failure of its job, so it has nothing to resolve.
        await StageAsync(EventCode.JobExecutionSucceeded, null, Ms(12), ct);
        await StageAsync(EventCode.JobExecutionYielded, EventReason.HandlerRescheduled, Ms(6), ct);
        await StageAsync(EventCode.JobExecutionYielded, EventReason.HandlerSuspended, Ms(7), ct);
        await StageAsync(EventCode.JobCancelled, null, Ms(8), ct);
        // A terminal failure's code on rows the read must still pass over: another subject kind and another
        // namespace, beside a note on the job.
        await StageAsync(EventCode.JobNoteRecorded, null, Ms(9), ct);
        await StageAsync(EventCode.JobFailed, null, Ms(10), ct, entity: EntityKind.Definition);
        await StageAsync(EventCode.JobFailed, null, Ms(11), ct, namespaceId: otherNamespaceId);

        var read = await ReadAsync(At(Start), Horizon, ct);

        Assert.Equal(alertable, read.Select(e => e.EventId));
        Assert.Empty(await ReadAlertsAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "The horizon is inclusive: an event stamped at it is read and one stamped a millisecond later is not")]
    public async Task Horizon_is_inclusive()
    {
        var ct = TestContext.Current.CancellationToken;
        var atHorizon = await StageFailureAsync(T0, ct);
        var pastHorizon = await StageFailureAsync(Ms(1), ct);

        Assert.Equal([atHorizon], (await ReadAsync(At(Start), T0, ct)).Select(e => e.EventId));
        Assert.Equal([atHorizon, pastHorizon], (await ReadAsync(At(Start), Ms(1), ct)).Select(e => e.EventId));
    }

    [Fact(
        DisplayName = "The cursor is a (stamp, execution, id) position: a same-stamp row after it is read, while the cursor's own row and earlier stamps are not"
    )]
    public async Task Cursor_is_the_stamp_execution_and_id_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var t1 = Ms(10);
        long[] staged = [await StageFailureAsync(t1, ct), await StageFailureAsync(t1, ct), await StageFailureAsync(t1, ct)];
        Array.Sort(staged);
        var (first, second, inverted) = (staged[0], staged[1], staged[2]);
        // The slow writer's shape: the highest id under the earliest stamp.
        await StagedEvents.StampAsync(Db, TestNamespaceId, inverted, T0, ct);

        // An id-only cursor at `first` would also take `inverted`; the position passes over it, because its
        // stamp is behind the cursor's.
        Assert.Equal([second], (await ReadAsync(At(t1, 1, first), Horizon, ct)).Select(e => e.EventId));
        Assert.Empty(await ReadAsync(At(t1, 1, second), Horizon, ct));
        Assert.Equal([inverted, first, second], (await ReadAsync(At(T0), Horizon, ct)).Select(e => e.EventId));
    }

    [Fact(DisplayName = "Rows come back by stamp, then execution number, then id, and the cursor walks a stamp larger than a page")]
    public async Task Rows_order_by_stamp_execution_and_id_and_the_cursor_walks_a_stamp_across_pages()
    {
        var ct = TestContext.Current.CancellationToken;
        var early = await StageFailureAsync(T0, ct);
        // One stamp's attempts, the later ones staged first, so their ids run against their execution order.
        var t1 = Ms(10);
        var third = await StageFailureAsync(t1, ct, executionNumber: 3);
        var firstA = await StageFailureAsync(t1, ct, executionNumber: 1);
        // A retry's success, so a page holds both kinds of alertable event, which SQL Server reads from two indexes.
        var second = await StageAsync(EventCode.JobExecutionSucceeded, null, t1, ct, executionNumber: 2);
        var firstB = await StageFailureAsync(t1, ct, executionNumber: 1);
        var late = await StageFailureAsync(Ms(20), ct);

        // Pages of two: the first ends inside the stamp, the second starts and ends inside it, the third leaves it.
        List<long[]> pages = [];
        var cursor = At(Start);
        while (await ReadAsync(cursor, Horizon, ct, batchSize: 2) is [_, ..] page)
        {
            pages.Add([.. page.Select(e => e.EventId)]);
            cursor = At(page[^1].CreatedAtUtc, page[^1].ExecutionNumber, page[^1].EventId);
        }

        // Of two rows at one stamp and execution, the lower id comes first, whatever order they were written in.
        long[] firsts = [Math.Min(firstA, firstB), Math.Max(firstA, firstB)];
        Assert.Equal(
            [
                [early, firsts[0]],
                [firsts[1], second],
                [third, late],
            ],
            pages
        );
    }

    [Fact(DisplayName = "Each row carries its definition's name, effective alert profile and channel, and the event's outcome and stamp")]
    public async Task Rows_carry_the_definition_policy_and_the_event_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        await Db.From<DefinitionEntity>()
            .Where(d => d.Id == DefId)
            .UpdateOnlyAsync(
                () =>
                    new DefinitionEntity
                    {
                        AlertChannelName = "ops",
                        AlertChannelNameOverride = "pager",
                        AlertProfileOverride = AlertProfile.OnFinalFailure,
                    },
                ct
            );
        var eventId = await StageAsync(EventCode.JobFailed, EventReason.NonRetryableException, T0, ct);

        var row = Assert.Single(await ReadAsync(At(Start), Horizon, ct));

        Assert.Equal(eventId, row.EventId);
        Assert.Equal(T0, row.CreatedAtUtc);
        Assert.Equal(JobIdValue, row.JobId);
        Assert.Equal(JobRefValue, row.JobRef);
        Assert.Equal("alertable-def", row.JobName);
        Assert.Equal(AlertProfile.OnFinalFailure, row.AlertProfile);
        Assert.Equal("pager", row.AlertChannelName);
        Assert.Equal(EventCode.JobFailed, row.EventCode);
        Assert.Equal(EventReason.NonRetryableException, row.Reason());
        Assert.Equal("staged", row.EventMessage);
        Assert.False(row.Superseded);
    }

    [Fact(DisplayName = "An event whose job was removed still reads back, with no ref")]
    public async Task An_event_whose_job_was_removed_reads_back_with_no_ref()
    {
        var ct = TestContext.Current.CancellationToken;
        var (removedId, _) = await Seeder.SeedJobAsync(TestNamespaceId, DefId, ct: ct);
        var eventId = await StageAsync(EventCode.JobFailed, EventReason.UnhandledException, T0, ct, jobId: removedId);
        await Db.From<JobStateEntity>().Where(r => r.Id == removedId).DeleteAsync(ct);
        await Db.From<JobEntity>().Where(j => j.Id == removedId).DeleteAsync(ct);

        var row = Assert.Single(await ReadAsync(At(Start), Horizon, ct));

        Assert.Equal((eventId, removedId), (row.EventId, row.JobId));
        Assert.Null(row.JobRef);
    }

    private static DateTime Ms(int milliseconds) => T0.AddMilliseconds(milliseconds);

    private static AlertsCursor At(DateTime utc, long executionNumber = 0, long eventId = 0) => new(utc, executionNumber, eventId);

    private async Task<IReadOnlyList<AlertableEvent>> ReadAsync(
        AlertsCursor cursor,
        DateTime horizonUtc,
        CancellationToken ct,
        int batchSize = 50
    ) =>
        (
            await Services
                .GetRequiredService<AlertsOperations>()
                .ListAlertableEventsAsync(TestNamespaceId, cursor, batchSize, horizonUtc, ct)
        ).Events;

    private Task<long> StageFailureAsync(DateTime stampUtc, CancellationToken ct, int executionNumber = 1) =>
        StageAsync(EventCode.JobFailed, EventReason.UnhandledException, stampUtc, ct, executionNumber: executionNumber);

    /// <summary>One event row at <paramref name="stampUtc"/>, carrying <paramref name="reason"/> in its details.</summary>
    private Task<long> StageAsync(
        EventCode code,
        string? reason,
        DateTime stampUtc,
        CancellationToken ct,
        EntityKind entity = EntityKind.Job,
        int? namespaceId = null,
        int executionNumber = 1,
        long? jobId = null,
        int? definitionId = null
    ) =>
        StagedEvents.InsertAsync(
            Db,
            new EventEntity
            {
                EventCode = code,
                NamespaceId = namespaceId ?? TestNamespaceId,
                EntityCode = entity,
                EntityId = entity == EntityKind.Job ? jobId ?? JobIdValue : DefId,
                LineageRootJobId = entity == EntityKind.Job ? jobId ?? JobIdValue : null,
                DefinitionId = definitionId ?? DefId,
                ExecutionNumber = executionNumber,
                EventMessage = "staged",
            },
            EventDetails.Write(("reason", reason)),
            ct,
            stampUtc
        );
}

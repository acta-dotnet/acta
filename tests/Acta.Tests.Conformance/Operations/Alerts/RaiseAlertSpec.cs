using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Alerts;

/// <summary>
/// Conformance for the manual-alert write path - the <c>raise_alert</c> slice and the
/// <see cref="JobContext.AlertAsync"/> seam that wraps it. Asserts the SQL contract (a null deduplication key
/// always inserts; a non-null key names an incident whose one open row absorbs every repeat, bumping
/// <c>occurrence_count</c> and leaving delivery/resolution untouched; once that row is resolved the next
/// raise opens a fresh incident rather than re-opening it), that bounded prose is truncated to
/// its column width, and that <c>ctx.AlertAsync</c> stamps the kind Manual, Pending delivery, and the
/// caller's key. Runs against SqlServer and Postgres via the provider one-liners.
/// </summary>
[ConformanceSpec(
    "raise-job-alert.write-and-dedupe",
    "Manual alert write collapses onto the open incident and truncates bounded prose",
    Area = "Alerts",
    Contract = "A null deduplication key always inserts, a non-null key collapses repeats onto its one open row, and a raise after resolution opens a fresh row."
)]
public sealed class RaiseAlertSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const int ExecNo = 3;

    // A real definition + job are seeded so the alert's (job_id, job_ref) pair satisfies
    // ck_alerts_job_ref_pair (raise_alert denormalizes job_ref from the jobs row).
    private long JobIdValue;
    private Guid JobRefValue;
    private int DefId;

    protected override async ValueTask AfterInitializeAsync()
    {
        await base.AfterInitializeAsync();
        var ct = TestContext.Current.CancellationToken;
        DefId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "alerting-def", ct: ct);
        (JobIdValue, JobRefValue) = await Seeder.SeedJobAsync(TestNamespaceId, DefId, ct: ct);
    }

    [Fact(DisplayName = "A null deduplication key inserts one manual alert row stamping the Manual kind and Pending delivery")]
    public async Task Run_inserts_one_manual_alert_row()
    {
        var ct = TestContext.Current.CancellationToken;

        await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            JobIdValue,
            AlertSeverity.Error,
            AlertKind.Manual,
            "boom",
            "it broke",
            channelName: "ops",
            AlertDeliveryStatus.Pending,
            deduplicationKey: null,
            ct
        );

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(AlertDeliveryStatus.Pending, row.DeliveryStatusCode);
        Assert.Equal(AlertSeverity.Error, row.SeverityCode);
        Assert.Equal(AlertKind.Manual, row.Kind);
        Assert.Equal(TestNamespaceId, row.NamespaceId);
        Assert.Equal(JobIdValue, row.JobId);
        Assert.Equal(1, row.OccurrenceCount);
        Assert.Null(row.DeduplicationKey);
        Assert.Null(row.ResolvedAtUtc);
    }

    [Fact(DisplayName = "Repeated null deduplication keys always insert fresh rows")]
    public async Task Null_deduplication_key_always_inserts_a_fresh_row()
    {
        var ct = TestContext.Current.CancellationToken;

        await RunAsync(Db, deduplicationKey: null, title: "first", ct);
        await RunAsync(Db, deduplicationKey: null, title: "second", ct);

        var rows = await ReadAlertsAsync(TestNamespaceId, ct);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Null(r.DeduplicationKey));
        Assert.All(rows, r => Assert.Equal(1, r.OccurrenceCount));
    }

    [Fact(
        DisplayName = "A non-null key collapses repeats onto its one open row and bumps occurrence_count, leaving delivery and resolution untouched"
    )]
    public async Task Non_null_deduplication_key_collapses_repeats_onto_the_open_incident()
    {
        var ct = TestContext.Current.CancellationToken;

        await RunAsync(Db, deduplicationKey: "same-key", title: "first", ct);
        await RunAsync(Db, deduplicationKey: "same-key", title: "second", ct);

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(2, row.OccurrenceCount);
        Assert.Equal("second", row.Title); // content refreshed on a hit
        // Suppress: a hit leaves delivery + resolution state alone (notify once per incident).
        Assert.Equal(AlertDeliveryStatus.Pending, row.DeliveryStatusCode);
        Assert.Null(row.ResolvedAtUtc);
    }

    [Fact(DisplayName = "A raise after the incident resolved opens a fresh row with fresh delivery, leaving the resolved row resolved")]
    public async Task Raise_after_resolution_opens_a_fresh_incident_rather_than_reopening()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<AlertsOperations>();

        await RunAsync(Db, deduplicationKey: "incident-key", title: "first", ct);
        var opened = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));

        // Settle the first incident's delivery before closing it. Without this the fresh row's Pending
        // status would be indistinguishable from an untouched one, and the fact would prove nothing about
        // the second incident notifying on its own.
        Assert.True(
            (
                await store.UpdateAlertDeliveryAsync(
                    opened.Id,
                    opened.Version,
                    AlertDeliveryStatus.Failed,
                    retryCount: 4,
                    retryAfterUtc: null,
                    ct
                )
            ).Updated
        );

        // Stamped directly rather than through a resolve verb: this fact is about the raise path's
        // reading of a resolved row, and the two resolve verbs each carry filters of their own.
        Assert.Equal(
            1,
            await Db.From<AlertEntity>()
                .Where(a => a.Id == opened.Id)
                .UpdateOnlyAsync(() => new AlertEntity { ResolvedAtUtc = DateTime.UtcNow }, ct)
        );

        await RunAsync(Db, deduplicationKey: "incident-key", title: "second", ct);

        var rows = await ReadAlertsAsync(TestNamespaceId, ct);
        Assert.Equal(2, rows.Count);

        // The closed row is untouched: same count, still resolved. A re-opening upsert would have moved
        // both.
        var closed = Assert.Single(rows, r => r.Id == opened.Id);
        Assert.Equal(1, closed.OccurrenceCount);
        Assert.NotNull(closed.ResolvedAtUtc);

        // The new incident notifies on its own: its own ref, Pending again, retry counter back at zero.
        var fresh = Assert.Single(rows, r => r.Id != opened.Id);
        Assert.NotEqual(opened.AlertRef, fresh.AlertRef);
        Assert.Equal(1, fresh.OccurrenceCount);
        Assert.Null(fresh.ResolvedAtUtc);
        Assert.Equal(AlertDeliveryStatus.Pending, fresh.DeliveryStatusCode);
        Assert.Equal(0, fresh.RetryCount);
    }

    [Fact(DisplayName = "A held raise answers its identity's open row, not a resolved one of the same stamp under a higher id")]
    public async Task Held_raise_answers_the_open_row_over_a_resolved_one_of_its_stamp()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<AlertsOperations>();
        await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 1), ct);
        var first = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(
            1,
            await Db.From<AlertEntity>()
                .Where(a => a.Id == first.Id)
                .UpdateOnlyAsync(() => new AlertEntity { ResolvedAtUtc = DateTime.UtcNow }, ct)
        );
        await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 2), ct);

        // Two incidents of one identity at one stamp, the open one under the lower id: the order a server whose ids
        // follow no commit order may give them. The resolved row is closed first, so one row stays open throughout.
        var rows = await ReadAlertsAsync(TestNamespaceId, ct);
        var (low, high) = (rows.Min(a => a.Id), rows.Max(a => a.Id));
        var (stamp, resolvedAt) = (DateTime.SpecifyKind(rows[0].CreatedAtUtc, DateTimeKind.Utc), DateTime.UtcNow);
        await Db.From<AlertEntity>()
            .Where(a => a.Id == high)
            .UpdateOnlyAsync(
                () =>
                    new AlertEntity
                    {
                        ResolvedAtUtc = resolvedAt,
                        LastProjectedExecutionNumber = 2,
                        CreatedAtUtc = stamp,
                    },
                ct
            );
        await Db.From<AlertEntity>()
            .Where(a => a.Id == low)
            .UpdateOnlyAsync(
                () =>
                    new AlertEntity
                    {
                        ResolvedAtUtc = null,
                        LastProjectedExecutionNumber = 1,
                        CreatedAtUtc = stamp,
                    },
                ct
            );

        // A replay of the open row's own attempt writes nothing, so the raise reads its answer back.
        var held = await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 1), ct);

        var open = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.ResolvedAtUtc is null);
        Assert.Equal(low, open.Id);
        Assert.Equal((open.OccurrenceCount, 1L, open.AlertRef), (held.OccurrenceCount, held.LastProjectedExecutionNumber, held.AlertRef));
    }

    [Fact(DisplayName = "A held raise with no open row answers the newer of two resolved incidents at one stamp, by its mark")]
    public async Task Held_raise_answers_the_newer_of_two_resolved_rows_of_its_stamp()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<AlertsOperations>();
        await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 1), ct);
        await ResolveOpenAsync(ct);
        await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 3), ct);
        await ResolveOpenAsync(ct);

        // The newer incident under the lower id, both at one stamp: the order a server whose ids follow no commit order
        // may give them.
        var rows = await ReadAlertsAsync(TestNamespaceId, ct);
        var (low, high) = (rows.Min(a => a.Id), rows.Max(a => a.Id));
        var stamp = DateTime.SpecifyKind(rows[0].CreatedAtUtc, DateTimeKind.Utc);
        foreach (var (id, mark) in new[] { (low, 3L), (high, 1L) })
        {
            await Db.From<AlertEntity>()
                .Where(a => a.Id == id)
                .UpdateOnlyAsync(() => new AlertEntity { LastProjectedExecutionNumber = mark, CreatedAtUtc = stamp }, ct);
        }

        // Attempt 2 is behind the newer incident's mark, so the raise writes nothing and reads its answer back.
        var held = await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 2), ct);

        var newer = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.Id == low);
        Assert.Equal((newer.OccurrenceCount, 3L, newer.AlertRef), (held.OccurrenceCount, held.LastProjectedExecutionNumber, held.AlertRef));
    }

    [Fact(DisplayName = "A replayed projected raise behind a resolved incident's mark leaves a newer unmarked open incident untouched")]
    public async Task Replayed_projected_raise_behind_a_resolved_mark_leaves_an_unmarked_open_row_untouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<AlertsOperations>();
        await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 5), ct);
        await ResolveOpenAsync(ct);

        // A manual raise opens a fresh incident with no projection mark while the closed row keeps mark 5.
        await RunAsync(Db, deduplicationKey: "projected-key", title: "manual", ct);
        var openBefore = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.ResolvedAtUtc is null);
        Assert.Equal(1, openBefore.OccurrenceCount);
        Assert.Null(openBefore.LastProjectedExecutionNumber);

        // Attempts 4 and 5 are already absorbed by the closed incident: each replay writes nothing and answers the open row.
        foreach (var replay in new[] { 4L, 5L })
        {
            var held = await store.RaiseAlertAsync(Projected(sourceExecutionNumber: replay), ct);
            var openAfter = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.ResolvedAtUtc is null);
            Assert.Equal(
                (openBefore.AlertRef, 1, (long?)null, "manual"),
                (openAfter.AlertRef, openAfter.OccurrenceCount, openAfter.LastProjectedExecutionNumber, openAfter.Title)
            );
            Assert.Equal((1, (long?)null, openBefore.AlertRef), (held.OccurrenceCount, held.LastProjectedExecutionNumber, held.AlertRef));
        }

        // A manual repeat and a strictly newer projected attempt still advance the open incident.
        await RunAsync(Db, deduplicationKey: "projected-key", title: "manual-2", ct);
        var advanced = await store.RaiseAlertAsync(Projected(sourceExecutionNumber: 6), ct);
        var updated = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.ResolvedAtUtc is null);
        Assert.Equal((openBefore.AlertRef, 3, 6L), (updated.AlertRef, updated.OccurrenceCount, updated.LastProjectedExecutionNumber));
        Assert.Equal((3, 6L, openBefore.AlertRef), (advanced.OccurrenceCount, advanced.LastProjectedExecutionNumber, advanced.AlertRef));
    }

    [Fact(DisplayName = "Bounded prose truncates to column width")]
    public async Task Bounded_prose_is_truncated_to_column_width()
    {
        var ct = TestContext.Current.CancellationToken;

        await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            JobIdValue,
            AlertSeverity.Warning,
            AlertKind.Manual,
            new string('t', 1000),
            new string('m', 1000),
            channelName: "ops",
            AlertDeliveryStatus.Pending,
            deduplicationKey: null,
            ct
        );

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(ActaSchema.Alert.Title.Size, row.Title.Length);
        Assert.Equal(ActaSchema.Alert.AlertMessage.Size, row.AlertMessage.Length);
    }

    [Fact(DisplayName = "AlertAsync stamps the Manual kind and carries the caller's deduplication key")]
    public async Task AlertAsync_through_context_stamps_kind_and_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await BuildContextAsync(ct);

        var alertRef = await ctx.AlertAsync("title", "message", AlertSeverity.Error, channelName: "ops", deduplicationKey: "ctx-key");

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(row.AlertRef, alertRef.Value);
        Assert.Equal(JobIdValue, row.JobId);
        Assert.Equal(AlertDeliveryStatus.Pending, row.DeliveryStatusCode);
        Assert.Equal(AlertKind.Manual, row.Kind);
        Assert.Equal("ctx-key", row.DeduplicationKey);
        Assert.Equal(1, row.OccurrenceCount);
        Assert.Null(row.ResolvedAtUtc);

        // No projected event behind an in-handler raise, so the row carries no projection mark and the
        // replay guard has nothing to hold back.
        Assert.Null(row.LastProjectedExecutionNumber);

        // A repeat of the key collapses onto the open row and answers its ref.
        Assert.Equal(
            alertRef,
            await ctx.AlertAsync("title", "again", AlertSeverity.Error, channelName: "ops", deduplicationKey: "ctx-key")
        );
    }

    [Fact(DisplayName = "ResolveAlertAsync resolves the open incident by its key, with the job's ref as actor, and then finds none open")]
    public async Task ResolveAlertAsync_through_context_resolves_the_open_incident()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await BuildContextAsync(ct);
        var alertRef = await ctx.AlertAsync("title", "message", AlertSeverity.Error, deduplicationKey: "resolve-key");

        Assert.True(await ctx.ResolveAlertAsync("resolve-key"));

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        Assert.Equal(alertRef.Value, row.AlertRef);
        Assert.NotNull(row.ResolvedAtUtc);
        var resolved = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.EntityCode == EntityKind.Alert && e.EntityId == row.Id && e.EventCode == EventCode.AlertResolved)
                .ToListAsync(ct)
        );
        Assert.Equal(ctx.JobRef.ToString(), resolved.Actor);
        Assert.StartsWith("job_", resolved.Actor);
        Assert.False(await ctx.ResolveAlertAsync("resolve-key"));
    }

    [Fact(DisplayName = "ResolveAlertAsync with a reason puts it on the alert.resolved event, after the alert's ref")]
    public async Task ResolveAlertAsync_with_a_reason_records_it_on_the_event()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = await BuildContextAsync(ct);
        var alertRef = await ctx.AlertAsync("title", "message", AlertSeverity.Error, deduplicationKey: "reason-key");

        Assert.True(await ctx.ResolveAlertAsync("reason-key", "Sara decided: RefundAnyway"));

        var row = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));
        var resolved = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.EntityCode == EntityKind.Alert && e.EntityId == row.Id && e.EventCode == EventCode.AlertResolved)
                .ToListAsync(ct)
        );
        Assert.Equal($"alert {alertRef}: Sara decided: RefundAnyway", resolved.EventMessage);
    }

    [Fact(DisplayName = "Raising with a non-null unknown jobId throws ArgumentException, not a provider constraint error")]
    public async Task Unknown_job_id_throws_argument_exception()
    {
        var ct = TestContext.Current.CancellationToken;
        var ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await AlertTestOps.RaiseAsync(
                Services,
                TestNamespace,
                999_999_999_999L,
                AlertSeverity.Warning,
                AlertKind.Manual,
                "t",
                "m",
                "default",
                AlertDeliveryStatus.Pending,
                null,
                ct
            )
        );
        Assert.Equal("jobId", ex.ParamName);
    }

    [Fact(DisplayName = "Raising into a namespace that does not exist is refused and writes no alert")]
    public async Task Unknown_namespace_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var title = Unique("no-namespace");
        var ex = await Assert.ThrowsAnyAsync<DbException>(async () =>
            await AlertTestOps.RaiseAsync(
                Services,
                Unique("no-such-namespace"),
                null,
                AlertSeverity.Warning,
                AlertKind.Manual,
                title,
                "m",
                "default",
                AlertDeliveryStatus.Pending,
                null,
                ct
            )
        );
        Assert.Contains("raise_alert: unknown namespace", ex.Message, StringComparison.Ordinal);
        Assert.Empty(await Db.From<AlertEntity>().Where(a => a.Title == title).ToListAsync(ct));
    }

    [Fact(DisplayName = "Raising with a null jobId still inserts a job-less alert")]
    public async Task Null_job_id_still_inserts()
    {
        var ct = TestContext.Current.CancellationToken;
        var count = await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            null,
            AlertSeverity.Warning,
            AlertKind.Manual,
            "t",
            "m",
            "default",
            AlertDeliveryStatus.Pending,
            null,
            ct
        );
        Assert.Equal(1, count.OccurrenceCount);
    }

    [Fact(DisplayName = "A repeat at a higher severity is sent again; one at the same or a lower severity is not")]
    public async Task A_repeat_is_sent_again_when_its_severity_rises()
    {
        var ct = TestContext.Current.CancellationToken;
        const string key = "severity-key";

        await RaiseAtAsync(AlertSeverity.Warning);
        await SettleAsync(AlertDeliveryStatus.Delivered);

        await RaiseAtAsync(AlertSeverity.Warning);
        await RaiseAtAsync(AlertSeverity.Info);
        Assert.Equal(AlertDeliveryStatus.Delivered, (await RowAsync()).DeliveryStatusCode);

        await RaiseAtAsync(AlertSeverity.Critical);
        var raised = await RowAsync();
        Assert.Equal(AlertSeverity.Critical, raised.SeverityCode);
        Assert.Equal(AlertDeliveryStatus.Pending, raised.DeliveryStatusCode);
        Assert.Equal(0, raised.RetryCount);
        Assert.Null(raised.RetryAfterUtc);
        Assert.Equal(4, raised.OccurrenceCount);

        Task RaiseAtAsync(AlertSeverity severity) =>
            AlertTestOps.RaiseAsync(
                Services,
                TestNamespace,
                JobIdValue,
                severity,
                AlertKind.Manual,
                "title",
                "message",
                channelName: "ops",
                AlertDeliveryStatus.Pending,
                key,
                ct
            );

        async Task<AlertEntity> RowAsync() => Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct));

        // Stamped directly, with the count and the reminder instant a settled delivery leaves behind.
        async Task SettleAsync(AlertDeliveryStatus status)
        {
            var id = (await RowAsync()).Id;
            var reminder = DateTime.UtcNow.AddDays(1);
            await Db.From<AlertEntity>()
                .Where(a => a.Id == id)
                .UpdateOnlyAsync(
                    () =>
                        new AlertEntity
                        {
                            DeliveryStatusCode = status,
                            RetryCount = 3,
                            RetryAfterUtc = reminder,
                        },
                    ct
                );
        }
    }

    private async Task<RuntimeJobContext> BuildContextAsync(CancellationToken ct)
    {
        await ExecutionFenceStaging.ExecutingAsync(Db, JobIdValue, ct, executionNumber: ExecNo);
        var job = ClaimTestOps.Claimed(
            jobId: JobIdValue,
            jobRef: new JobRef(JobRefValue),
            definitionId: DefId,
            correlationKey: "corr-ctx",
            executionNumber: ExecNo
        );

        return new RuntimeJobContext(
            job,
            jobName: "alerting-job",
            namespaceName: TestNamespace,
            namespaceId: TestNamespaceId,
            leaseTtlSeconds: 180,
            jobOperations: Services.GetRequiredService<JobsOperations>(),
            signals: Services.GetRequiredService<SignalsOperations>(),
            alerts: Services.GetRequiredService<AlertsOperations>(),
            executionStore: Services.GetRequiredService<ExecutionOperations>(),
            serializers: Services.GetRequiredService<IJobPayloadSerializerRegistry>(),
            locks: Services.GetRequiredService<LocksOperations>(),
            ct: ct,
            firing: null,
            deadlineAtUtc: null,
            workerId: JobStateStaging.StagedWorkerId
        );
    }

    /// <summary>A raise of one keyed identity that projects the job's attempt <paramref name="sourceExecutionNumber"/>, as the projector raises.</summary>
    private RaiseAlertCommand Projected(long sourceExecutionNumber) =>
        RaiseAlertCommand.Create(
            TestNamespace,
            JobIdValue,
            AlertSeverity.Warning,
            AlertKind.FirstFailure,
            "attempt failed",
            "message",
            "ops",
            AlertDeliveryStatus.Pending,
            "projected-key",
            sourceExecutionNumber
        );

    // Stamped directly, as the facts above close an incident.
    private async Task ResolveOpenAsync(CancellationToken ct)
    {
        var open = Assert.Single(await ReadAlertsAsync(TestNamespaceId, ct), a => a.ResolvedAtUtc is null);
        Assert.Equal(
            1,
            await Db.From<AlertEntity>()
                .Where(a => a.Id == open.Id)
                .UpdateOnlyAsync(() => new AlertEntity { ResolvedAtUtc = DateTime.UtcNow }, ct)
        );
    }

    private Task RunAsync(IDbSession db, string? deduplicationKey, string title, CancellationToken ct) =>
        AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            JobIdValue,
            AlertSeverity.Warning,
            AlertKind.Manual,
            title,
            "message",
            channelName: "ops",
            AlertDeliveryStatus.Pending,
            deduplicationKey,
            ct
        );
}

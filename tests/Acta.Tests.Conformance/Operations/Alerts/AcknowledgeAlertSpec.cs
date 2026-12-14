using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Alerts;

/// <summary>Conformance for the operator acknowledge on IAlerts: stamp and audit once, idempotent repeat, no deferral of a due reminder.</summary>
[ConformanceSpec(
    "alert.acknowledge",
    "Acknowledge stamps and audits an alert once",
    Area = "Control",
    Contract = "Acknowledge stamps and audits alert.acknowledged once, repeats without a second event, keeps a due reminder due, and reports NotFound for an unknown ref."
)]
[Deploys("add-numbers")]
public sealed class AcknowledgeAlertSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AcknowledgeAlertSpec>>
{
    // Raises an alert against a freshly-enqueued job, so its auto-increment JobId is guaranteed unique
    // (unlike a fabricated constant) and scopes the alert's audit events precisely even across repeated
    // runs against a persistent live database.
    private async Task<(AlertRef AlertRef, long JobId)> RaiseAlertAsync(CancellationToken ct)
    {
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );

        await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            enqueued.JobId,
            AlertSeverityCode.Info,
            AlertKindCode.Manual,
            "ack-resolve-spec alert",
            "ack-resolve-spec message",
            "default",
            AlertDeliveryStatusCode.Pending,
            null,
            ct
        );

        var alert = await Db.From<AlertEntity>().Where(a => a.JobId == enqueued.JobId).SingleOrDefaultAsync(ct);
        Assert.NotNull(alert);
        return (new AlertRef(alert!.AlertRef), enqueued.JobId);
    }

    private async Task<AlertEntity> AlertRowAsync(long jobId, CancellationToken ct)
    {
        var alert = await Db.From<AlertEntity>().Where(a => a.JobId == jobId).SingleOrDefaultAsync(ct);
        Assert.NotNull(alert);
        return alert!;
    }

    [Fact(DisplayName = "AcknowledgeAsync sets the timestamp, audits alert.acknowledged, and updates the acknowledged list filter")]
    public async Task Acknowledge_applies_and_audits()
    {
        var ct = TestContext.Current.CancellationToken;
        var (alertRef, jobId) = await RaiseAlertAsync(ct);

        var result = await Jobs.As("spec-actor").Alerts.AcknowledgeAsync(alertRef, "looks fine", ct);

        Assert.Equal(ControlAction.Applied, result.Action);
        Assert.NotNull(result.AcknowledgedAtUtc);
        Assert.Null(result.ResolvedAtUtc);

        // The event's subject is the alert; the job it concerns stays on the lineage dimension.
        var evt = await Db.From<EventEntity>()
            .Where(e => e.LineageRootJobId == jobId && e.EventCode == EventCode.AlertAcknowledged)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(evt);
        Assert.Equal(EntityCode.Alert, evt!.EntityCode);
        Assert.Equal("spec-actor", evt.Actor);
        Assert.Null(EventDetail(evt, "actor"));
        Assert.Contains($"alert {alertRef}", evt.EventMessage);
        Assert.Contains("looks fine", evt.EventMessage);

        var acknowledgedOnly = await Jobs.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: TestNamespace, AcknowledgedOnly: true), ct);
        Assert.Contains(acknowledgedOnly.Items, a => a.AlertRef == alertRef);

        var unacknowledgedOnly = await Jobs.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: TestNamespace, AcknowledgedOnly: false), ct);
        Assert.DoesNotContain(unacknowledgedOnly.Items, a => a.AlertRef == alertRef);
    }

    [Fact(DisplayName = "Re-acknowledging an already-acknowledged alert is Applied without mutation and emits no second event")]
    public async Task Reacknowledge_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (alertRef, jobId) = await RaiseAlertAsync(ct);

        var first = await Jobs.Alerts.AcknowledgeAsync(alertRef, ct: ct);
        var second = await Jobs.Alerts.AcknowledgeAsync(alertRef, ct: ct);

        Assert.Equal(ControlAction.Applied, second.Action);
        Assert.Equal(first.AcknowledgedAtUtc, second.AcknowledgedAtUtc);

        var eventCount = await Db.From<EventEntity>()
            .Where(e => e.LineageRootJobId == jobId && e.EventCode == EventCode.AlertAcknowledged)
            .CountAsync(ct);
        Assert.Equal(1, eventCount);
    }

    [Fact(DisplayName = "AcknowledgeAsync does not defer a reminder that is already due")]
    public async Task Acknowledge_does_not_defer_a_due_reminder()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Services.GetRequiredService<AlertsOperations>();
        var (alertRef, jobId) = await RaiseAlertAsync(ct);

        // A delivered alert whose next notification has come round.
        var row = await AlertRowAsync(jobId, ct);
        Assert.True(
            (
                await store.UpdateAlertDeliveryAsync(
                    row.Id,
                    row.Version,
                    AlertDeliveryStatusCode.Delivered,
                    retryCount: 0,
                    retryAfterUtc: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    ct
                )
            ).Updated
        );
        var due = await store.ListDeliverableAlertsAsync(
            Runtime.RegisteredNamespaceIds[TestNamespace],
            50,
            new AlertsCursor(DateTime.MinValue, 0L, 0L),
            after: null,
            ct
        );
        Assert.Contains(due.Alerts, a => a.AlertId == row.Id);

        Assert.Equal(ControlAction.Applied, (await Jobs.Alerts.AcknowledgeAsync(alertRef, ct: ct)).Action);

        // Acknowledging says an operator has seen it, not that the condition cleared - only resolving says
        // that. It bumps the row (modified_at_utc, version), and the reminder still fires: an alert nobody
        // has fixed must not go quiet because somebody clicked it.
        var acknowledged = await AlertRowAsync(jobId, ct);
        Assert.NotNull(acknowledged.AcknowledgedAtUtc);
        Assert.Null(acknowledged.ResolvedAtUtc);
        due = await store.ListDeliverableAlertsAsync(
            Runtime.RegisteredNamespaceIds[TestNamespace],
            50,
            new AlertsCursor(DateTime.MinValue, 0L, 0L),
            after: null,
            ct
        );
        Assert.Contains(due.Alerts, a => a.AlertId == row.Id);
    }

    [Fact(DisplayName = "AcknowledgeAsync and ResolveAsync return NotFound for an unknown alert ref")]
    public async Task Unknown_alert_is_notfound()
    {
        var ct = TestContext.Current.CancellationToken;

        var ack = await Jobs.Alerts.AcknowledgeAsync(AlertRef.New(), ct: ct);
        Assert.Equal(ControlAction.NotFound, ack.Action);
        Assert.Null(ack.AcknowledgedAtUtc);
        Assert.Null(ack.ResolvedAtUtc);

        var resolve = await Jobs.Alerts.ResolveAsync(AlertRef.New(), ct: ct);
        Assert.Equal(ControlAction.NotFound, resolve.Action);
        Assert.Null(resolve.AcknowledgedAtUtc);
        Assert.Null(resolve.ResolvedAtUtc);
    }
}

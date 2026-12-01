using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Alerts;

/// <summary>
/// An acknowledge or a manual resolve that waits for its alert row reads the row as the holder left it: behind a first
/// control it answers the first one's instant and writes no audit event of its own.
/// </summary>
public sealed class PgAlertControlLockSpec : ActaStorageTestBase<PgConformanceFixture>
{
    // A fact holds an alert row until the control waits on it, which would stall any spec that scans alerts.
    protected override bool OwnSchema => true;

    private IAlerts Alerts => Services.GetRequiredService<IJobs>().Alerts;

    [Fact(DisplayName = "An acknowledge that waits for its alert row answers the holder's instant and audits nothing")]
    public Task An_acknowledge_behind_a_held_row_reads_it_after_the_wait() =>
        ControlBehindAHolderAsync(
            "acknowledged_at_utc",
            "acknowledge_alert_lock",
            EventCode.AlertAcknowledged,
            async (alertRef, ct) => (await Alerts.AcknowledgeAsync(alertRef, ct: ct)).AcknowledgedAtUtc,
            a => a.AcknowledgedAtUtc
        );

    [Fact(DisplayName = "A resolve that waits for its alert row answers the holder's instant and audits nothing")]
    public Task A_resolve_behind_a_held_row_reads_it_after_the_wait() =>
        ControlBehindAHolderAsync(
            "resolved_at_utc",
            "resolve_alert_lock",
            EventCode.AlertResolved,
            async (alertRef, ct) => (await Alerts.ResolveAsync(alertRef, ct: ct)).ResolvedAtUtc,
            a => a.ResolvedAtUtc
        );

    private async Task ControlBehindAHolderAsync(
        string column,
        string lockStatement,
        EventCode audit,
        Func<AlertRef, CancellationToken, Task<DateTime?>> control,
        Func<AlertEntity, DateTime?> stamped
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var raised = await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            null,
            AlertSeverityCode.Info,
            AlertKindCode.Manual,
            "lock",
            "lock",
            "default",
            AlertDeliveryStatusCode.Pending,
            null,
            ct
        );

        // The holder is a first control in flight: it has stamped the row and not yet committed.
        await using var holderConnection = await Db.OpenConnectionAsync(ct);
        await using var holder = await holderConnection.BeginTransactionAsync(ct);
        await using (var cmd = holderConnection.CreateCommand())
        {
            cmd.Transaction = holder;
            cmd.CommandText = $"UPDATE {Db.Qualify("alerts")} SET {column} = now() WHERE alert_ref = '{raised.AlertRef}'";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }

        var controlling = control(new AlertRef(raised.AlertRef), ct);
        await LockWaitProbe.WaitAsync(Db, lockStatement, LockWait.Row, controlling, holder, ct);
        await holder.CommitAsync(ct);

        var answered = await controlling.WaitAsync(SpecWaits.Gate, ct);
        var alert = await Db.From<AlertEntity>().Where(a => a.AlertRef == raised.AlertRef).SingleOrDefaultAsync(ct);
        Assert.NotNull(alert);
        Assert.NotNull(answered);
        Assert.Equal(stamped(alert), answered);
        Assert.Equal(
            0,
            await Db.From<EventEntity>()
                .Where(e => e.EntityCode == EntityCode.Alert && e.EntityId == alert.Id && e.EventCode == audit)
                .CountAsync(ct)
        );
    }
}

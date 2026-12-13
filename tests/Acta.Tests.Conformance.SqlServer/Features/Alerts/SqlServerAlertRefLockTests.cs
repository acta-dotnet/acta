using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Alerts;

/// <summary>
/// SQL Server acknowledge and manual resolve take an alert's id from <c>ux_alerts_ref</c> and lock its row by primary
/// key in a second statement, so neither holds the ref's key while it waits for a row a delete holds.
/// </summary>
public sealed class SqlServerAlertRefLockTests : ActaStorageTestBase<SqlServerConformanceFixture>
{
    // The fact holds an alert row locked until a control call waits on it, which would stall any spec that scans alerts.
    protected override bool OwnSchema => true;

    [Theory(DisplayName = "A control call waiting on an alert row a delete holds lets the delete finish and answers NotFound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_control_call_waiting_on_a_held_alert_row_holds_no_key_the_delete_needs(bool acknowledge)
    {
        var ct = TestContext.Current.CancellationToken;
        var alerts = Services.GetRequiredService<AlertsOperations>();
        var raised = await alerts.RaiseAlertAsync(
            RaiseAlertCommand.Create(
                TestNamespace,
                null,
                AlertSeverityCode.Warning,
                AlertKindCode.Manual,
                "held",
                "held",
                "default",
                AlertDeliveryStatusCode.Pending,
                Unique("held"),
                sourceExecutionNumber: null
            ),
            ct
        );
        var alertRef = new AlertRef(raised.AlertRef);
        var alert = Assert.Single(await Db.From<AlertEntity>().Where(a => a.AlertRef == raised.AlertRef).ToListAsync(ct));

        // A delete's first half: the row, held exclusively by its primary key, no index key yet.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var delete = await connection.BeginTransactionAsync(ct);
        await using (var hold = connection.CreateCommand())
        {
            hold.Transaction = delete;
            hold.CommandText = $"UPDATE {Db.Qualify("alerts")} SET occurrence_count = occurrence_count WHERE alert_id = {alert.Id}";
            Assert.Equal(1, await hold.ExecuteNonQueryAsync(ct));
        }

        Task<ControlAction> control = acknowledge ? AcknowledgeAsync() : ResolveAsync();
        await LockWaitProbe.WaitAsync(Db, "@p_alert_ref", LockWait.Row, control, delete, ct);

        // Its second half: every index key of the row, the ref's among them. A control call that held that key while it
        // waits for the row would deadlock with this statement.
        await using (var remove = connection.CreateCommand())
        {
            remove.Transaction = delete;
            remove.CommandText = $"DELETE FROM {Db.Qualify("alerts")} WHERE alert_id = {alert.Id}";
            Assert.Equal(1, await remove.ExecuteNonQueryAsync(ct));
        }
        await delete.CommitAsync(ct);

        Assert.Equal(ControlAction.NotFound, await control);

        async Task<ControlAction> AcknowledgeAsync() => (await alerts.AcknowledgeAsync(alertRef, ct: ct)).Action;
        async Task<ControlAction> ResolveAsync() => (await alerts.ResolveAsync(alertRef, ct: ct)).Action;
    }
}

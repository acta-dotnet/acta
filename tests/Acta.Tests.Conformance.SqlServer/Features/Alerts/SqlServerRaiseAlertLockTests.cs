using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Alerts;

/// <summary>
/// SQL Server <c>raise_alert</c> seeks an alert identity under <c>UPDLOCK</c> with no range lock, so an open raise holds
/// its identity's rows and no gap of <c>ix_alerts_deduplication_key_identity</c> around them.
/// </summary>
public sealed class SqlServerRaiseAlertLockTests : ActaStorageTestBase<SqlServerConformanceFixture>
{
    // The fact holds a raise open on one alert identity, which would stall any spec that scans alerts.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A raise held open on one alert identity leaves the next identity in its key gap free to raise")]
    public async Task Held_raise_does_not_block_the_neighbouring_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        // The namespace holds no other identity, so the neighbour's open incident is the key right after the held one.
        await RaiseAsync("gap.b", ct);

        await using var holder = await Db.OpenConnectionAsync(ct);
        await using var hold = await holder.BeginTransactionAsync(ct);
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var held = Command("gap.a");
        await Db.ExecuteInTransactionAsync(
            hold,
            new StoreCommand("RaiseAlert"),
            cmd =>
            {
                cmd.Add(dialect, ActaSchema.Namespace.NamespaceName, held.JobNamespace);
                cmd.Add(dialect, ActaSchema.Alert.JobId, held.JobId);
                cmd.Add(dialect, ActaSchema.Alert.AlertSeverityCode, (short)held.Severity);
                cmd.Add(dialect, ActaSchema.Alert.AlertKindCode, (short)held.Kind);
                cmd.Add(dialect, ActaSchema.Alert.Title, held.Title);
                cmd.Add(dialect, ActaSchema.Alert.AlertMessage, held.Message);
                cmd.Add(dialect, ActaSchema.Alert.ChannelName, held.ChannelName);
                cmd.Add(dialect, ActaSchema.Alert.DeliveryStatusCode, (short)held.DeliveryStatus);
                cmd.Add(dialect, ActaSchema.Alert.DeduplicationKey, held.DeduplicationKey);
                cmd.Add(dialect, ActaSchema.Sql.SourceExecutionNumber, held.SourceExecutionNumber);
                cmd.Add(dialect, ActaSchema.Alert.AlertRef, held.AlertRef);
                cmd.Add(dialect, ActaSchema.JobState.ExecutionNumber, (long?)null);
                cmd.Add(dialect, ActaSchema.JobState.LeasedByWorkerId, (int?)null);
            },
            static _ => 0,
            ct
        );

        var neighbour = RaiseAsync("gap.b", ct);
        // The held raise stays open until the fact ends, so a neighbour that waited on it would never return.
        var first = await Task.WhenAny(neighbour, Task.Delay(SpecWaits.Gate, ct));
        Assert.True(first == neighbour, "the neighbouring identity's raise waited on the open raise");
        Assert.Equal(2, (await neighbour).OccurrenceCount);
    }

    private Task<RaiseAlertResponse> RaiseAsync(string key, CancellationToken ct) =>
        Services.GetRequiredService<AlertsOperations>().RaiseAlertAsync(Command(key), ct);

    private RaiseAlertCommand Command(string key) =>
        RaiseAlertCommand.Create(
            TestNamespace,
            null,
            AlertSeverity.Warning,
            AlertKind.Manual,
            "gap",
            "gap",
            "default",
            AlertDeliveryStatus.Pending,
            key,
            sourceExecutionNumber: null
        );
}

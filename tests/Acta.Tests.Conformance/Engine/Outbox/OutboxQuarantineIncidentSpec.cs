using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Operations.Outbox;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Outbox;

/// <summary>
/// Conformance for the namespace's quarantine incident across relay passes: it is open exactly while the source holds
/// quarantined rows, whichever pass put them there and whatever emptied the quarantine.
/// </summary>
[ConformanceSpec(
    "outbox.quarantine-incident",
    "The quarantine incident is open exactly while rows are quarantined",
    Area = "Outbox",
    Contract = "A relay pass keeps the namespace's one quarantine incident open while its source holds quarantined rows and resolves it once none remain."
)]
public sealed class OutboxQuarantineIncidentSpec : OutboxRelayHostBase
{
    [Fact(
        DisplayName = "A pass opens the incident on finding quarantined rows, later passes leave it open, and an emptied quarantine resolves it"
    )]
    public async Task The_incident_follows_the_quarantine()
    {
        var ct = TestContext.Current.CancellationToken;

        // A clean source gives a pass nothing to report.
        await RunRelayPassAsync(ct);
        Assert.Empty(await IncidentsAsync(ct));

        // Rows found with no open incident open one, and the next pass, finding them still held, leaves it as it is.
        var held = await SeedQuarantinedAsync(Unique("held"));
        await RunRelayPassAsync(ct);
        await RunRelayPassAsync(ct);
        var incident = Assert.Single(await IncidentsAsync(ct));
        Assert.Null(incident.ResolvedAtUtc);
        // The kind that is reminded while it is open and that no recovery of the relay job closes.
        Assert.Equal(AlertKindCode.Condition, incident.Kind);

        // The pass that applies the operator's discard finds the quarantine empty and resolves the incident.
        var discard = await Services
            .GetRequiredService<IJobs>()
            .As("op-1")
            .Outbox.DiscardAsync(TestNamespace, [new JobRef(held)], reasonMessage: "poison payload", ct: ct);
        Assert.Equal(ControlAction.Accepted, discard.Action);
        await RunRelayPassAsync(ct);
        Assert.NotNull(Assert.Single(await IncidentsAsync(ct)).ResolvedAtUtc);
    }

    private async Task<IReadOnlyList<AlertEntity>> IncidentsAsync(CancellationToken ct)
    {
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        return await Db.From<AlertEntity>()
            .Where(a => a.NamespaceId == namespaceId && a.DeduplicationKey == OutboxJob.QuarantineAlertKey)
            .ToListAsync(ct);
    }
}

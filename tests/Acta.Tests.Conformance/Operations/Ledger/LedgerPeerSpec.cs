using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>
/// A host reaches a ledger that is not its own through <c>IJobs.For</c>. The spec's schema is the peer, deployed and
/// named as each fact needs, and the host's own ledger is the suite's shared schema.
/// </summary>
[ConformanceSpec(
    "ledger-peer.reached",
    "A host reaches a peer ledger by a name that ledger answers to",
    Area = "Catalog",
    Contract = "Calls through For run on the peer, hand out its address and record the operator, once its database holds a ledger that answers to the registered name."
)]
public sealed class LedgerPeerSpec : LedgerSpecBase
{
    [Fact(
        DisplayName = "An enqueue through a peer lands in the peer addressed to it, its handle and As act there, and the host's own ledger refuses the ref"
    )]
    public async Task An_enqueue_through_a_peer_lands_in_the_peer()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = await DeployPeerAsync("analytics", ct);
        await using var host = await HostAsync("analytics");
        var jobs = host.GetRequiredService<IJobs>();

        var held = await jobs.For("analytics").EnqueueAsync(Request(ns), ct);
        var other = await jobs.As("alice").For("analytics").EnqueueAsync(Request(ns), ct);

        Assert.Equal("analytics", held.JobRef.Ledger);
        Assert.Equal(JobStatusCode.Ready, (await Services.GetRequiredService<IJobs>().GetAsync(held.JobRef.Bare, ct))?.Status);
        await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.GetAsync(held.JobRef, ct));
        // The handle calls the ledger that gave it out, and the operator named before For is the one recorded there.
        await held.CancelAsync("Duplicate", ct);
        await other.CancelAsync("Duplicate", ct);
        Assert.Null((await ReadSingleEventAsync(held.JobId, EventCode.JobCancelled, ct)).Actor);
        Assert.Equal("alice", (await ReadSingleEventAsync(other.JobId, EventCode.JobCancelled, ct)).Actor);
        Assert.Same(jobs.For("analytics"), jobs.For(" Analytics "));
    }

    [Fact(
        DisplayName = "A peer registered under one of its ledger's aliases is reached, and its refs carry the ledger's own name once the host has read it"
    )]
    public async Task A_peer_registered_under_an_alias_is_reached()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = await DeployPeerAsync("analytics", ct);
        await RenameAsync(Assert.Single(await ReadLedgersAsync(ct)).Id, "reports", "analytics", ct);
        await using var host = await HostAsync("analytics");

        var peer = host.GetRequiredService<IJobs>().For("analytics");
        var job = await peer.EnqueueAsync(Request(ns), ct);

        // The first call names the peer before it has connected, so it prints the registered name; every later one prints
        // the ledger's own, and the ledger answers to both.
        Assert.Equal("analytics", job.JobRef.Ledger);
        Assert.Equal("reports", (await peer.GetAsync(job.JobRef, ct))?.JobRef.Ledger);
        Assert.Equal("reports", (await peer.EnqueueAsync(Request(ns), ct)).JobRef.Ledger);
    }

    [Fact(
        DisplayName = "A peer with no ledger, an unnamed ledger or another name is refused at each call, and is reached once its ledger answers"
    )]
    public async Task A_peer_that_does_not_answer_is_refused_until_it_does()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HostAsync("analytics");
        await using var misnamed = await HostAsync("zz");
        var peer = host.GetRequiredService<IJobs>().For("analytics");

        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => peer.GetAsync(JobRef.New(), ct));
        Assert.Contains("'analytics'", none.Message, StringComparison.Ordinal);
        Assert.Contains("has no ledger", none.Message, StringComparison.Ordinal);

        await DeployPeerAsync(ledgerName: null, ct);
        var unnamed = await Assert.ThrowsAsync<InvalidOperationException>(() => peer.GetAsync(JobRef.New(), ct));
        Assert.Contains("no name", unnamed.Message, StringComparison.Ordinal);

        // The same host, with no restart: the check is made again on the next connection.
        await DeployPeerAsync("analytics", ct);
        Assert.Null(await peer.GetAsync(JobRef.New(), ct));

        var other = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            misnamed.GetRequiredService<IJobs>().For("zz").GetAsync(JobRef.New(), ct)
        );
        Assert.Contains("is ledger 'analytics'", other.Message, StringComparison.Ordinal);
        // A refused ledger is not kept: the read of the ledger itself is refused too, however often it is asked.
        await Assert.ThrowsAsync<InvalidOperationException>(() => misnamed.GetRequiredService<IJobs>().For("zz").Ledger.GetAsync(ct));
        Assert.Null(misnamed.GetRequiredService<IJobs>().For("zz").Ledger.Current);
    }

    [Fact(DisplayName = "A peer whose schema was never migrated is refused, and the host creates nothing in it")]
    public async Task A_peer_with_no_schema_is_refused_and_left_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        var absent = Unique("peer").Replace('-', '_');
        await using var host = await HostAsync("analytics", absent);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.GetRequiredService<IJobs>().For("analytics").GetAsync(JobRef.New(), ct)
        );

        Assert.Equal(0, await Fixture.CountTablesAsync(absent));
    }

    private static EnqueueJobRequest Request(string ns) =>
        new(ns, DurableNamesFirstManifest.Job, JobPayload.Json(new TestJobs.AddNumbers(1, 2)), DelaySeconds: 3600);

    // Deploys the add-numbers job into a namespace of its own in the peer, its ledger named as given.
    private async Task<string> DeployPeerAsync(string? ledgerName, CancellationToken ct)
    {
        var ns = Unique("ns");
        var deployed = await DeployAsync(ns, ledgerName, ct);
        Assert.True(deployed.ExitCode == 0, deployed.Error);
        return ns;
    }

    // A host whose own ledger is the suite's shared schema and whose peer is this spec's schema, or the one given.
    private async Task<ServiceProvider> HostAsync(string peerName, string? peerSchema = null)
    {
        var own = await Fixture.CreateSchemaAsync();
        var services = new ServiceCollection();
        // No arguments is a host and not a verb, whatever the test runner's own command line is.
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => null;
        try
        {
            services.UseActa(j =>
            {
                Fixture.ApplyProvider(j, own.SchemaName);
                Fixture.ApplyPeer(j, peerName, peerSchema ?? Schema.SchemaName);
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        return services.BuildServiceProvider(validateScopes: true);
    }
}

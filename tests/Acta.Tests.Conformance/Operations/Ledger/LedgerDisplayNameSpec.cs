using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>A deploy writes the display name and description its host configures, and leaves alone what it does not.</summary>
[ConformanceSpec(
    "ledger-display-name.configured",
    "A deploy writes the display name and description its host configures",
    Area = "Catalog",
    Contract = "A deploy writes the DisplayName and Description its host configures over the row's, leaves one it does not configure, and writes neither when dry or refused."
)]
public sealed class LedgerDisplayNameSpec : LedgerSpecBase
{
    // Text beyond ASCII: a provider that stored it narrowed would never find the row as configured.
    private const string Display = "Zahodna Evropa čšž 東京";
    private const string Notes = "Naročila in računi";

    private static void Described(SqlProviderOptions options) => (options.DisplayName, options.Description) = (Display, Notes);

    [Fact(DisplayName = "A first deploy writes the configured display name and description beside the name, and its host holds them")]
    public async Task A_first_deploy_writes_the_configured_display_name_and_description()
    {
        var ct = TestContext.Current.CancellationToken;

        var deployed = await DeployAsync(
            Unique("first"),
            o =>
            {
                o.LedgerName = "prod";
                Described(o);
            },
            ct
        );

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(("prod", Display, Notes), (row.LedgerName, row.DisplayName, row.Description));
        Assert.Equal((Display, Notes), (deployed.Ledger?.DisplayName, deployed.Ledger?.Description));
    }

    [Fact(
        DisplayName = "A later deploy writes a configured value over the one the row has, and leaves a column its host does not configure, the name and the ref"
    )]
    public async Task A_later_deploy_writes_what_it_configures_and_leaves_the_rest()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("first"), "prod", ct)).ExitCode);
        var added = Assert.Single(await ReadLedgersAsync(ct));
        await DescribeAsync(added.Id, "By hand", "Set by an operator", ct);

        var deployed = await DeployAsync(Unique("second"), o => o.DisplayName = Display, ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(
            (added.LedgerRef, "prod", Display, "Set by an operator"),
            (row.LedgerRef, row.LedgerName, row.DisplayName, row.Description)
        );
        Assert.Equal(Display, deployed.Ledger?.DisplayName);

        // A host that configures neither leaves both.
        var plain = await DeployAsync(Unique("third"), ledgerName: null, ct);

        Assert.True(plain.ExitCode == 0, plain.Error);
        row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((Display, "Set by an operator"), (row.DisplayName, row.Description));
        // The one warning is the first deploy naming the ledger: a display name is written without one.
        Assert.Single(Warnings);
    }

    [Fact(DisplayName = "A deploy whose display name and description the row already holds does not wait on the ledger lock")]
    public async Task A_deploy_that_finds_its_display_name_and_description_takes_no_lock()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite names no lock: its deploy transaction holds the one write lock.");
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("first"), Described, ct)).ExitCode);
        await using var provider = Build(
            j => j.OverrideNamespace<DurableNamesFirstManifest>(Unique("holder")).AddWorker<DurableNamesFirstManifest>(),
            First,
            ContractDriftMode.Fail
        );
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await new AcquireSchemaLockHandler(
            connection,
            provider.GetRequiredService<SqlResourceCatalog>(),
            SchemaMigrations.CommandTimeoutSeconds
        ).HandleAsync(
            new AcquireSchemaLockCommand(holder, AcquireSchemaLockHandler.LedgerLockKey(provider.GetRequiredService<DbSession>().Schema)),
            ct
        );

        var deployed = await DeployAsync(Unique("second"), Described, ct).WaitAsync(SpecWaits.Gate, ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
    }

    [Fact(DisplayName = "A dry run and a deploy refused for contract drift leave the display name and description as they found them")]
    public async Task A_dry_run_and_a_refused_deploy_write_neither()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("refused");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        await DescribeAsync(Assert.Single(await ReadLedgersAsync(ct)).Id, "By hand", description: null, ct);

        var dryRun = await DeployAsync(Unique("dry"), Described, ct, "--dry-run");
        var refused = await RunAsync(
            j =>
            {
                j.OverrideNamespace<DurableNamesRenamedManifest>(ns).AddWorker<DurableNamesRenamedManifest>();
                j.Services.Configure<SqlProviderOptions>(Described);
            },
            Second,
            ContractDriftMode.Fail,
            ct,
            "deploy"
        );

        Assert.True(dryRun.ExitCode == 0, dryRun.Error);
        Assert.Equal(1, refused.ExitCode);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(("By hand", null), (row.DisplayName, row.Description));
    }

    [Fact(DisplayName = "Two deploys that configure different display names at once both pass, and the row holds the later one's")]
    public async Task Two_deploys_with_different_display_names_both_pass()
    {
        var ct = TestContext.Current.CancellationToken;

        var (first, second) = await DeployTogetherAsync(o => o.DisplayName = "First", o => o.DisplayName = "Second", ct);

        Assert.True(first.ExitCode == 0, first.Error);
        Assert.True(second.ExitCode == 0, second.Error);
        // The second waits for the first's commit, finds another display name than its own, and writes over it.
        Assert.Equal("Second", Assert.Single(await ReadLedgersAsync(ct)).DisplayName);
    }

    /// <summary>The operator's hand edit of a ledger row's display name and description.</summary>
    private Task DescribeAsync(int ledgerId, string? displayName, string? description, CancellationToken ct) =>
        Db.From<LedgerEntity>()
            .Where(l => l.Id == ledgerId)
            .UpdateOnlyAsync(() => new LedgerEntity { DisplayName = displayName, Description = description }, ct);
}

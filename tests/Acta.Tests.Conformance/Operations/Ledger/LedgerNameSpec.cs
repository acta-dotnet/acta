using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>A configured ledger name names an unnamed ledger once, and a ledger with another name refuses it.</summary>
[ConformanceSpec(
    "ledger-name.answers-to",
    "A configured name names an unnamed ledger once, and other names are refused",
    Area = "Catalog",
    Contract = "A deploy with LedgerName names an unnamed ledger once, and a deploy or start with a name other than the ledger's is refused, the deploy writing nothing."
)]
public sealed class LedgerNameSpec : LedgerSpecBase
{
    [Fact(DisplayName = "A first deploy with a name gives the new ledger that name and prints it first")]
    public async Task A_first_deploy_with_a_name_names_the_ledger()
    {
        var ct = TestContext.Current.CancellationToken;

        var deployed = await DeployAsync(Unique("first"), "prod", ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal("prod", row.LedgerName);
        Assert.Equal("prod", deployed.Ledger?.LedgerName);
        Assert.Equal("ledger prod", deployed.Lines[0]);
    }

    [Fact(DisplayName = "A later deploy with a name names an unnamed ledger once, and keeps its row")]
    public async Task A_later_deploy_names_an_unnamed_ledger_once()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("unnamed"), ledgerName: null, ct)).ExitCode);
        var unnamed = Assert.Single(await ReadLedgersAsync(ct));

        var named = await DeployAsync(Unique("named"), " Prod ", ct);
        var again = await DeployAsync(Unique("again"), "prod", ct);

        Assert.True(named.ExitCode == 0, named.Error);
        Assert.True(again.ExitCode == 0, again.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((unnamed.Id, unnamed.CreatedAtUtc, "prod"), (row.Id, row.CreatedAtUtc, row.LedgerName));
    }

    [Fact(DisplayName = "A deploy with a name names an unnamed row added by hand, and keeps the row")]
    public async Task A_deploy_names_a_row_added_by_hand()
    {
        var ct = TestContext.Current.CancellationToken;
        const string added = "Added by hand";
        await Db.From<LedgerEntity>().InsertAsync<int>(new LedgerEntity { Description = added }, ct);

        var deployed = await DeployAsync(Unique("named"), "prod", ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((1, added, "prod"), (row.Id, row.Description, row.LedgerName));
    }

    [Fact(DisplayName = "Two deploys naming an unnamed ledger differently at once end with one name and one refusal")]
    public async Task Two_deploys_naming_it_differently_end_with_one_name()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("unnamed"), ledgerName: null, ct)).ExitCode);

        var (alpha, beta) = await DeployTogetherAsync("alpha", "beta", ct);

        Assert.True(alpha.ExitCode == 0, alpha.Error);
        Assert.Equal(1, beta.ExitCode);
        Assert.Contains("'beta'", beta.Error, StringComparison.Ordinal);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
    }

    [Fact(DisplayName = "The deploy that names the ledger warns that the name is permanent, and no dry run or later deploy does")]
    public async Task The_deploy_that_names_the_ledger_warns_once()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("unnamed"), ledgerName: null, ct)).ExitCode);
        Assert.Equal(0, (await DeployAsync(Unique("dry"), "prod", ct, "--dry-run")).ExitCode);
        Assert.Empty(Warnings);

        Assert.Equal(0, (await DeployAsync(Unique("named"), "prod", ct)).ExitCode);
        Assert.Equal(0, (await DeployAsync(Unique("again"), "prod", ct)).ExitCode);

        Assert.Equal(
            "Acta ledger is now named (prod). The name is permanent: every ref this ledger hands out carries it, and a host "
                + "configured with another name is refused.",
            Assert.Single(Warnings)
        );
    }

    [Theory(DisplayName = "Of two deploys that name a ledger alike at once, both pass and one warns that it named it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_deploys_naming_it_alike_warn_once(bool unnamedRow)
    {
        var ct = TestContext.Current.CancellationToken;
        if (unnamedRow)
        {
            Assert.Equal(0, (await DeployAsync(Unique("unnamed"), ledgerName: null, ct)).ExitCode);
        }

        var (first, second) = await DeployTogetherAsync("prod", "prod", ct);

        Assert.True(first.ExitCode == 0, first.Error);
        Assert.True(second.ExitCode == 0, second.Error);
        Assert.Equal("prod", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
        Assert.Contains("is now named (prod)", Assert.Single(Warnings), StringComparison.Ordinal);
    }

    [Theory(
        DisplayName = "A deploy with a name the ledger does not answer to exits 1, prints nothing, changes no row, and writes no namespace"
    )]
    [InlineData]
    [InlineData("--force")]
    [InlineData("--json")]
    public async Task A_name_the_ledger_does_not_answer_to_is_refused(params string[] flags)
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);
        var before = Assert.Single(await ReadLedgersAsync(ct));
        var ns = Unique("beta");

        var refused = await DeployAsync(ns, "beta", ct, flags);

        Assert.Equal(1, refused.ExitCode);
        Assert.Empty(refused.Lines);
        Assert.Null(refused.Ledger);
        Assert.Contains("'beta'", refused.Error, StringComparison.Ordinal);
        Assert.Contains("'alpha'", refused.Error, StringComparison.Ordinal);
        var after = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((before.Id, before.LedgerName), (after.Id, after.LedgerName));
        Assert.Null(await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct));
    }

    [Theory(DisplayName = "A migrate with a name the ledger does not answer to exits 1 after its schema report, which names no ledger")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_migrate_with_a_name_the_ledger_does_not_answer_to_reports_no_ledger(bool json)
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);

        var refused = await RunVerbAsync(Unique("beta"), "beta", wrap: null, ct, json ? ["migrate", "--json"] : ["migrate"]);

        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("'beta'", refused.Error, StringComparison.Ordinal);
        var schema = Schema.SchemaName;
        Assert.Equal(
            json
                ? $"{{\"ledger\":null,\"schema\":\"{schema}\",\"applied\":[],\"refused\":false,\"namespaces\":[]}}"
                : $"schema {schema} is up to date",
            Assert.Single(refused.Lines)
        );
    }

    [Fact(DisplayName = "A deploy with the ledger's own name passes, and under --json prints the ledger first")]
    public async Task The_ledgers_own_name_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);

        var deployed = await DeployAsync(Unique("again"), "alpha", ct, "--json");

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
        Assert.StartsWith(
            "{\"ledger\":{\"ledgerName\":\"alpha\",\"displayName\":null,\"description\":null},",
            deployed.Lines[0],
            StringComparison.Ordinal
        );
    }

    [Fact(DisplayName = "A host with no worker and a name the ledger does not answer to does not start")]
    public async Task A_host_with_no_worker_and_the_wrong_name_does_not_start()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => StartHostAsync(ns: null, "beta", ct));

        Assert.Contains("'beta'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("'alpha'", thrown.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A deploy from a host with no worker prints the ledger, and is refused under a name the ledger does not answer to")]
    public async Task A_deploy_with_no_worker_checks_the_name()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);

        var idle = await RunVerbAsync(ns: null, "alpha", wrap: null, ct, "deploy");
        var refused = await RunVerbAsync(ns: null, "beta", wrap: null, ct, "deploy");

        Assert.True(idle.ExitCode == 0, idle.Error);
        Assert.Equal("ledger alpha", idle.Lines[0]);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("'beta'", refused.Error, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "With no name configured nothing is checked: a named ledger takes any host and any deploy")]
    public async Task With_no_name_configured_nothing_is_checked()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);

        var deployed = await DeployAsync(Unique("unnamed"), ledgerName: null, ct);
        await using (var host = await StartHostAsync(Unique("start"), ledgerName: null, ct))
        {
            Assert.Equal("alpha", (await host.Jobs.Ledger.GetAsync(ct))?.LedgerName);
        }

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
    }
}

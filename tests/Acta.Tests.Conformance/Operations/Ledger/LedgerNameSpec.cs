using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>A configured ledger name names an unnamed ledger once, and a ledger that answers to other names refuses it.</summary>
[ConformanceSpec(
    "ledger-name.answers-to",
    "A configured name names an unnamed ledger once, and other names are refused",
    Area = "Catalog",
    Contract = "A deploy with LedgerName names an unnamed ledger once, and a deploy or start with a name the ledger does not answer to is refused, the deploy writing nothing."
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
        Assert.Equal($"ledger prod ({new LedgerRef(row.LedgerRef)})", deployed.Lines[0]);
    }

    [Fact(DisplayName = "A later deploy with a name names an unnamed ledger once, and keeps its row and ref")]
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
        Assert.Equal((unnamed.Id, unnamed.LedgerRef, "prod"), (row.Id, row.LedgerRef, row.LedgerName));
    }

    [Fact(DisplayName = "A deploy with a name names an unnamed row added by hand, and keeps its id and ref")]
    public async Task A_deploy_names_a_row_added_by_hand()
    {
        var ct = TestContext.Current.CancellationToken;
        var added = Guid.CreateVersion7();
        await Db.From<LedgerEntity>().InsertAsync<int>(new LedgerEntity { LedgerRef = added }, ct);

        var deployed = await DeployAsync(Unique("named"), "prod", ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((1, added, "prod"), (row.Id, row.LedgerRef, row.LedgerName));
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

        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(
            $"Acta ledger ({new LedgerRef(row.LedgerRef)}) is now named (prod). The name is permanent: every ref this ledger "
                + "hands out carries it, and a host configured with another name is refused.",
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
        Assert.Contains(new LedgerRef(before.LedgerRef).ToString(), refused.Error, StringComparison.Ordinal);
        var after = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal((before.Id, before.LedgerName, before.Aliases), (after.Id, after.LedgerName, after.Aliases));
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

    [Fact(DisplayName = "A deploy with one of the ledger's aliases passes, leaves its name, and prints the ledger with its aliases")]
    public async Task An_alias_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        await RenameAsync(row.Id, "alpha", "eu1,beta", ct);

        var deployed = await DeployAsync(Unique("beta"), "beta", ct, "--json");

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
        Assert.StartsWith(
            $"{{\"ledger\":{{\"ledgerRef\":\"{new LedgerRef(row.LedgerRef)}\",\"ledgerName\":\"alpha\",\"ledgerAliases\":[\"eu1\",\"beta\"],"
                + "\"displayName\":null,\"description\":null,\"createdAtUtc\":\"",
            deployed.Lines[0],
            StringComparison.Ordinal
        );
        Assert.Matches("\"createdAtUtc\":\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(\\.\\d+)?Z\"\\}", deployed.Lines[0]);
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
        Assert.StartsWith("ledger alpha (ldg_", idle.Lines[0], StringComparison.Ordinal);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("'beta'", refused.Error, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "After a hand rename that keeps the old name as an alias, a host with the old name starts and deploys")]
    public async Task A_renamed_ledger_still_answers_to_its_old_name()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("alpha"), "alpha", ct)).ExitCode);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        await RenameAsync(row.Id, "gamma", "alpha", ct);

        await using (var host = await StartHostAsync(Unique("start"), "alpha", ct))
        {
            Assert.Equal("gamma", (await host.Jobs.Ledger.GetAsync(ct))?.LedgerName);
        }

        var deployed = await DeployAsync(Unique("deploy"), "alpha", ct);
        Assert.True(deployed.ExitCode == 0, deployed.Error);
        var after = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(("gamma", "alpha"), (after.LedgerName, after.Aliases));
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

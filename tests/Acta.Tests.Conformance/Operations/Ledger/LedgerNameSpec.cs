using System.Data.Common;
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

    [Fact(DisplayName = "A deploy with a name names the newest of two unnamed rows and leaves the older one")]
    public async Task A_deploy_names_only_the_newest_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var older = await Db.From<LedgerEntity>().InsertAsync<int>(new LedgerEntity { LedgerRef = Guid.CreateVersion7() }, ct);
        var newer = await Db.From<LedgerEntity>().InsertAsync<int>(new LedgerEntity { LedgerRef = Guid.CreateVersion7() }, ct);

        var deployed = await DeployAsync(Unique("named"), "prod", ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        Assert.Equal(
            new (int, string?)[] { (older, null), (newer, "prod") },
            (await ReadLedgersAsync(ct)).Select(l => (l.Id, l.LedgerName))
        );
    }

    [Fact(DisplayName = "Two deploys naming an unnamed ledger differently at once end with one name and one refusal")]
    public async Task Two_deploys_naming_it_differently_end_with_one_name()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("unnamed"), ledgerName: null, ct)).ExitCode);
        (int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger) alpha;
        (int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger) beta;
        if (Db.Provider == DbProvider.Sqlite)
        {
            // SQLite's one writer runs the two one after the other; the first's hook only shows that it named the row.
            var named = false;
            alpha = await DeployAsync(
                Unique("alpha"),
                "alpha",
                inner => new HoldingSession(inner, "RegisterLedger", after: true, _ => Task.FromResult(named = true)),
                ct
            );
            beta = await DeployAsync(Unique("beta"), "beta", ct);
            Assert.True(named);
        }
        else
        {
            // The first has named the row and holds it uncommitted when the second reaches it.
            var named = new TaskCompletionSource<DbTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var alphaRun = DeployAsync(
                Unique("alpha"),
                "alpha",
                inner => new HoldingSession(inner, "RegisterLedger", after: true, transaction =>
                {
                    named.TrySetResult(transaction);
                    return release.Task;
                }),
                ct
            );
            Task<(int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger)>? betaRun = null;
            try
            {
                var holder = await named.Task.WaitAsync(SpecWaits.Gate, ct);
                betaRun = DeployAsync(Unique("beta"), "beta", ct);
                // Without read-committed snapshot SQL Server's second deploy waits in its read of the row, and otherwise in
                // its update; both statements name ledger_aliases.
                var statement = Db.Provider == DbProvider.SqlServer ? "ledger_aliases" : "SET ledger_name";
                await LockWaitProbe.WaitAsync(Db, statement, LockWait.Row, betaRun, holder, ct);
            }
            finally
            {
                release.TrySetResult();
            }

            alpha = await alphaRun;
            beta = await betaRun;
        }

        Assert.True(alpha.ExitCode == 0, alpha.Error);
        Assert.Equal(1, beta.ExitCode);
        Assert.Contains("'beta'", beta.Error, StringComparison.Ordinal);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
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
            Assert.Equal("gamma", (await host.Operations.Ledger.GetAsync(ct))?.LedgerName);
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
            Assert.Equal("alpha", (await host.Operations.Ledger.GetAsync(ct))?.LedgerName);
        }

        Assert.True(deployed.ExitCode == 0, deployed.Error);
        Assert.Equal("alpha", Assert.Single(await ReadLedgersAsync(ct)).LedgerName);
    }
}

using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>A database's first deploy gives it its one ledger row, and only a committed deploy leaves it.</summary>
[ConformanceSpec(
    "register-ledger.first-deploy",
    "The first deploy gives a database its ledger, and only a commit keeps it",
    Area = "Catalog",
    Contract = "A database's first committed deploy adds its one ledgers row, ledger_id 1, later deploys add none, and a refused deploy or a dry run leaves no row."
)]
public sealed class RegisterLedgerSpec : LedgerSpecBase
{
    [Fact(
        DisplayName = "The first deploy adds the one ledger row with id 1, a later one changes nothing in it, and both know its ref and print it first"
    )]
    public async Task The_first_deploy_adds_one_row_and_a_later_one_none()
    {
        var ct = TestContext.Current.CancellationToken;

        var first = await DeployAsync(Unique("first"), ledgerName: null, ct);
        Assert.True(first.ExitCode == 0, first.Error);
        var added = Assert.Single(await ReadLedgersAsync(ct));
        var second = await DeployAsync(Unique("second"), ledgerName: null, ct);

        Assert.True(second.ExitCode == 0, second.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(1, row.Id);
        Assert.Equal(
            (added.Id, added.LedgerRef, added.LedgerName, added.Aliases, added.DisplayName, added.Description, added.CreatedAtUtc),
            (row.Id, row.LedgerRef, row.LedgerName, row.Aliases, row.DisplayName, row.Description, row.CreatedAtUtc)
        );
        Assert.Null(row.LedgerName);
        Assert.Equal(new LedgerRef(row.LedgerRef), first.Ledger?.LedgerRef);
        Assert.Equal(new LedgerRef(row.LedgerRef), second.Ledger?.LedgerRef);
        Assert.Equal($"ledger {new LedgerRef(row.LedgerRef)} (no name)", first.Lines[0]);
        Assert.Equal(first.Lines[0], second.Lines[0]);
    }

    [Fact(DisplayName = "Two first deploys at once add one ledger row: the second waits on the ledger lock and finds the first one's")]
    public async Task Two_first_deploys_add_one_row()
    {
        var ct = TestContext.Current.CancellationToken;
        (int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger) first;
        (int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger) second;
        if (Db.Provider == DbProvider.Sqlite)
        {
            // SQLite's one writer runs the two one after the other; the first's hook only shows that it reached its insert.
            var reached = false;
            first = await DeployAsync(
                Unique("first"),
                ledgerName: null,
                inner => new HoldingSession(inner, "RegisterLedger", after: false, _ => Task.FromResult(reached = true)),
                ct
            );
            second = await DeployAsync(Unique("second"), ledgerName: null, ct);
            Assert.True(reached);
        }
        else
        {
            // The first holds the ledger lock and has not inserted yet when the second asks for the lock.
            var locked = new TaskCompletionSource<DbTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstRun = DeployAsync(
                Unique("first"),
                ledgerName: null,
                inner => new HoldingSession(inner, "RegisterLedger", after: false, transaction =>
                {
                    locked.TrySetResult(transaction);
                    return release.Task;
                }),
                ct
            );
            Task<(int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger)>? secondRun = null;
            try
            {
                var holder = await locked.Task.WaitAsync(SpecWaits.Gate, ct);
                secondRun = DeployAsync(Unique("second"), ledgerName: null, ct);
                var statement = Db.Provider == DbProvider.SqlServer ? "sp_getapplock @p_key" : "pg_advisory_xact_lock(CAST(";
                await LockWaitProbe.WaitAsync(Db, statement, LockWait.ApplicationLock, secondRun, holder, ct);
            }
            finally
            {
                release.TrySetResult();
            }

            first = await firstRun;
            second = await secondRun;
        }

        Assert.True(first.ExitCode == 0, first.Error);
        Assert.True(second.ExitCode == 0, second.Error);
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(new LedgerRef(row.LedgerRef), first.Ledger?.LedgerRef);
        Assert.Equal(new LedgerRef(row.LedgerRef), second.Ledger?.LedgerRef);
    }

    [Fact(DisplayName = "A deploy refused for contract drift and a dry run leave no ledger row, and neither prints nor answers one")]
    public async Task A_refused_deploy_and_a_dry_run_leave_no_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("refused");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        await Db.From<LedgerEntity>().Where(l => l.Id > 0).DeleteAsync(ct);

        var refused = await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");
        var dryRun = await DeployAsync(Unique("dry"), ledgerName: null, ct, "--dry-run");

        Assert.Equal(1, refused.ExitCode);
        Assert.True(dryRun.ExitCode == 0, dryRun.Error);
        Assert.Null(dryRun.Ledger);
        Assert.DoesNotContain(refused.Lines, l => l.StartsWith("ledger ", StringComparison.Ordinal));
        Assert.DoesNotContain(dryRun.Lines, l => l.StartsWith("ledger ", StringComparison.Ordinal));
        Assert.Empty(await ReadLedgersAsync(ct));
        await using var provider = Build(
            j => j.OverrideNamespace<DurableNamesFirstManifest>(Unique("answer")).AddWorker<DurableNamesFirstManifest>(),
            First,
            ContractDriftMode.Fail
        );
        var (ledger, _) = await provider.GetRequiredService<CatalogDeployer>().DeployAsync(force: false, dryRun: true, ct);
        Assert.Null(ledger);
        Assert.Null(provider.GetRequiredService<LedgerRegistry>().Current);
        Assert.Empty(await ReadLedgersAsync(ct));
    }

    [Fact(DisplayName = "A deploy into a ledger that exists does not wait on the ledger lock")]
    public async Task A_deploy_into_an_existing_ledger_takes_no_lock()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite names no lock: its deploy transaction holds the one write lock.");
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("first"), ledgerName: null, ct)).ExitCode);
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

        var deployed = await DeployAsync(Unique("second"), ledgerName: null, ct).WaitAsync(SpecWaits.Gate, ct);

        Assert.True(deployed.ExitCode == 0, deployed.Error);
    }

    [Fact(DisplayName = "A deploy that skips every namespace, as older or as already recorded, still adds the ledger row")]
    public async Task A_deploy_that_skips_every_namespace_still_adds_the_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("skipped");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy")).ExitCode);

        // First deployed there before and Second is current, so First is the older build and writes nothing there.
        await Db.From<LedgerEntity>().Where(l => l.Id > 0).DeleteAsync(ct);
        var older = await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy");
        Assert.True(older.ExitCode == 0, older.Error);
        Assert.Equal(
            Second,
            (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct))!.DeploymentVersion
        );
        Assert.Single(await ReadLedgersAsync(ct));

        await Db.From<LedgerEntity>().Where(l => l.Id > 0).DeleteAsync(ct);
        await using (
            var start = Build(
                j => j.OverrideNamespace<DurableNamesFirstManifest>(ns).AddWorker<DurableNamesFirstManifest>(),
                First,
                ContractDriftMode.Fail
            )
        )
        {
            await start.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);
        }

        Assert.Single(await ReadLedgersAsync(ct));
    }

    [Fact(DisplayName = "A host start under MigrateOnStartup adds the ledger row and loads it")]
    public async Task A_start_under_migrate_on_startup_adds_the_row()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var host = await StartHostAsync(Unique("start"), ledgerName: null, ct);

        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal(new LedgerRef(row.LedgerRef), (await host.Jobs.Ledger.GetAsync(ct))?.LedgerRef);
    }
}

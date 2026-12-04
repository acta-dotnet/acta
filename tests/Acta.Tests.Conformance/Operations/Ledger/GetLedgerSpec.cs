using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>The database's ledger is its one <c>ledgers</c> row, read as a host loads it.</summary>
[ConformanceSpec(
    "get-ledger.one-row",
    "The database's ledger is its one ledgers row",
    Area = "Reads",
    Contract = "ILedger.GetAsync answers the ledgers row or null, and fails naming a stored name that breaks the name rule, and a second row is refused."
)]
[Collection(SchemaDdlAlone.Name)]
public sealed class GetLedgerSpec : LedgerSpecBase
{
    [Fact(DisplayName = "Applying the migrations alone leaves the ledgers table empty")]
    public async Task The_migrations_add_no_ledger_row()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: null);
        await Fixture.ApplyMigrationsAsync(probe.ConnectionString, probe.SchemaName, ct);

        await using var connection = await Fixture.OpenConnectionAsync(probe.ConnectionString, ct);
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {SchemaQualifier.Qualify(Fixture.DialectToken, probe.SchemaName, "ledgers")}";

        Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact(DisplayName = "A database with no ledger row answers null")]
    public async Task No_row_answers_null()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Null(await Services.GetRequiredService<IJobs>().Ledger.GetAsync(ct));
    }

    [Fact(DisplayName = "A second ledger row added by hand is refused, whether it leaves ledger_id to its default or names another id")]
    public async Task A_second_row_added_by_hand_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await InsertAsync(new LedgerEntity { DisplayName = "first" }, ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var named = connection.CreateCommand();
        named.CommandText =
            $"INSERT INTO {SchemaQualifier.Qualify(Fixture.DialectToken, Schema.SchemaName, "ledgers")} (ledger_id, display_name) VALUES (2, 'third')";

        // PostgreSQL and SQL Server give the first the default, 1, which the key refuses; SQLite gives it the next rowid, 2,
        // which the check refuses, as it refuses the second everywhere.
        await Assert.ThrowsAnyAsync<DbException>(() => InsertAsync(new LedgerEntity { DisplayName = "second" }, ct));
        await Assert.ThrowsAnyAsync<DbException>(() => named.ExecuteNonQueryAsync(ct));

        Assert.Equal("first", Assert.Single(await ReadLedgersAsync(ct)).DisplayName);
    }

    [Fact(DisplayName = "A display name and a description set by hand come back as written")]
    public async Task Display_text_comes_back_as_written()
    {
        var ct = TestContext.Current.CancellationToken;
        const string displayName = "Zürich Ledger 東京 ✓";
        const string description = "Settlement ledger for the EU entities.";
        await InsertAsync(new LedgerEntity { DisplayName = displayName, Description = description }, ct);

        var ledger = await FreshHostLedgerAsync(ct);

        Assert.Equal((displayName, description), (ledger?.DisplayName, ledger?.Description));
    }

    [Fact(DisplayName = "A stored name that is not a ledger name fails the read and names the value")]
    public async Task A_stored_name_that_breaks_the_rule_fails_the_read()
    {
        var ct = TestContext.Current.CancellationToken;
        await InsertAsync(new LedgerEntity { LedgerName = "Prod-1" }, ct);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => FreshHostLedgerAsync(ct));

        Assert.Contains("'Prod-1'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("ledger_name", thrown.Message, StringComparison.Ordinal);
    }

    [Fact(
        DisplayName = "ILedger.Current is null until the process reads the ledger, then the copy it read, then the one its own deploy committed"
    )]
    public async Task Current_is_the_copy_the_process_holds()
    {
        var ct = TestContext.Current.CancellationToken;
        await InsertAsync(new LedgerEntity { Description = "Added by hand" }, ct);
        await using var provider = Build(
            j =>
            {
                j.OverrideNamespace<DurableNamesFirstManifest>(Unique("current")).AddWorker<DurableNamesFirstManifest>();
                j.Services.Configure<SqlProviderOptions>(o => o.LedgerName = "eu");
            },
            First,
            ContractDriftMode.Fail,
            "deploy"
        );
        var ledger = provider.GetRequiredService<IJobs>().Ledger;

        Assert.Null(ledger.Current);
        var read = Assert.IsType<GetLedgerResponse>(await ledger.GetAsync(ct));
        Assert.Null(read.LedgerName);
        Assert.Same(read, ledger.Current);

        var error = new StringWriter();
        var exitCode = await provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single().RunAsync(TextWriter.Null, error, ct);

        // The process's own deploy named the ledger, and the process holds the row as that deploy committed it.
        Assert.True(exitCode == 0, error.ToString());
        var row = Assert.Single(await ReadLedgersAsync(ct));
        Assert.Equal("eu", row.LedgerName);
        var current = Assert.IsType<GetLedgerResponse>(ledger.Current);
        Assert.Equal(("eu", "Added by hand"), (current.LedgerName, current.Description));
    }

    private Task<int> InsertAsync(LedgerEntity row, CancellationToken ct) => Db.From<LedgerEntity>().InsertAsync<int>(row, ct);

    /// <summary>The ledger a host that never loaded one reads.</summary>
    private async Task<GetLedgerResponse?> FreshHostLedgerAsync(CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.UseActa(j => Fixture.ApplyProvider(j, Schema.SchemaName));
        await using var provider = services.BuildServiceProvider();
        return await provider.GetRequiredService<IJobs>().Ledger.GetAsync(ct);
    }
}

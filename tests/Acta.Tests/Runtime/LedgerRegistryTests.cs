using System.Data;
using System.Data.Common;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The host's copy of its ledger: its three states, the compare-and-swap that keeps a newer copy, the name rule, and when
/// a name the copy does not answer to reads the row again.
/// </summary>
public sealed class LedgerRegistryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LedgerRegistry Registry(string? configured = null) => new(new SqlProviderOptions { LedgerName = configured });

    private static GetLedgerResponse Ledger(string? name) => new(name, DisplayName: null, Description: null);

    [Fact]
    public void A_new_registry_was_never_loaded()
    {
        Assert.Null(Registry().Current);
    }

    [Fact]
    public void A_load_with_no_row_is_loaded_with_no_ledger()
    {
        var registry = Registry();

        var loaded = registry.Replace(null, null);

        Assert.Same(loaded, registry.Current);
        Assert.Null(loaded.Ledger);
    }

    [Fact]
    public void A_load_with_a_row_holds_the_ledger()
    {
        var registry = Registry();
        var ledger = Ledger("prod");

        registry.Replace(null, ledger);

        Assert.Same(ledger, registry.Current?.Ledger);
    }

    [Fact]
    public void A_replace_from_the_value_it_saw_stores_the_newer_ledger()
    {
        var registry = Registry();
        var seen = registry.Replace(null, null);
        var ledger = Ledger("prod");

        var held = registry.Replace(seen, ledger);

        Assert.Same(ledger, held.Ledger);
        Assert.Same(held, registry.Current);
    }

    [Fact]
    public void A_replace_from_a_value_another_load_replaced_keeps_that_load()
    {
        var registry = Registry();
        var newer = registry.Replace(null, Ledger("prod"));

        var held = registry.Replace(null, null);

        Assert.Same(newer, held);
        Assert.Same(newer, registry.Current);
    }

    [Fact]
    public void A_deploy_stores_its_ledger_over_a_load_that_found_none_and_a_late_load_keeps_it()
    {
        var registry = Registry();
        registry.Replace(null, null);
        var ledger = Ledger("prod");

        registry.Store(ledger);
        var held = registry.Replace(null, null);

        Assert.Same(ledger, held.Ledger);
        Assert.Same(ledger, registry.Current?.Ledger);
    }

    [Theory]
    [InlineData(null, "prod")]
    [InlineData("prod", null)]
    [InlineData("prod", "prod")]
    public void The_name_rule_passes(string? configured, string? stored)
    {
        Registry(configured).Check(Ledger(stored));
    }

    [Fact]
    public void The_name_rule_passes_a_database_with_no_ledger()
    {
        Registry("prod").Check(null);
    }

    [Fact]
    public void The_name_rule_compares_ordinally()
    {
        Assert.Throws<InvalidOperationException>(() => Registry("prod").Check(Ledger("Prod")));
    }

    [Fact]
    public void The_name_rule_refuses_a_ledger_with_another_name_and_says_what_to_do()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => Registry("beta").Check(Ledger("alpha")));

        Assert.Contains("'beta'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("'alpha'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("Point the host at its own database", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("LedgerName", thrown.Message, StringComparison.Ordinal);
    }

    // A ledger's name never changes once written, so a named copy answers for the row; the stub throws on any read.
    [Fact]
    public async Task A_named_copy_refuses_another_name_and_address_without_a_read()
    {
        var registry = Registry();
        registry.Replace(null, Ledger("eu"));
        var handler = new GetLedgerHandler(new DbSessionStub(), registry);

        Assert.Null(await handler.FindAsync("us", Ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => handler.CheckAsync(new JobRef(JobRef.New().Value, "us"), Ct).AsTask());
    }

    [Fact]
    public async Task A_copy_with_no_name_reads_the_row_once_and_then_holds_its_name()
    {
        var registry = Registry();
        registry.Replace(null, Ledger(null));
        var session = new LedgerRowSession("eu");
        var handler = new GetLedgerHandler(session, registry);

        var found = await handler.FindAsync("eu", Ct);
        var other = await handler.FindAsync("us", Ct);

        Assert.Equal("eu", found?.LedgerName);
        Assert.Null(other);
        Assert.Equal(1, session.Reads);
        Assert.Equal("eu", registry.Current?.Ledger?.LedgerName);
    }

    [Fact]
    public async Task GetAsync_reloads_when_no_ledger_row_was_held_and_caches_once_loaded()
    {
        var registry = Registry();
        registry.Replace(null, null);
        var session = new LedgerRowSession("eu");
        var handler = new GetLedgerHandler(session, registry);

        var first = await handler.HandleAsync(new GetLedgerQuery(null), Ct);
        var second = await handler.HandleAsync(new GetLedgerQuery(null), Ct);

        Assert.Equal("eu", first?.LedgerName);
        Assert.Equal("eu", second?.LedgerName);
        Assert.Equal(1, session.Reads);
        Assert.Equal("eu", registry.Current?.Ledger?.LedgerName);
    }

    /// <summary>Answers every read with one ledgers row of the given name, and counts the reads.</summary>
    private sealed class LedgerRowSession(string name) : DbSessionStub
    {
        public int Reads { get; private set; }

        public override async Task<T> QueryAsync<T>(
            string stem,
            Action<DbCommand> bind,
            Func<DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken ct
        )
        {
            Reads++;
            using var table = new DataTable();
            table.Columns.Add("ledger_name");
            table.Columns.Add("display_name");
            table.Columns.Add("description");
            table.Rows.Add(name, null, null);
            using var reader = table.CreateDataReader();
            return await read(reader, ct);
        }
    }
}

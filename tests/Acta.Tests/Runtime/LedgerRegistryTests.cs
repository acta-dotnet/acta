using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>The host's copy of its ledger: its three states, the compare-and-swap that keeps a newer copy, and the name rule.</summary>
public sealed class LedgerRegistryTests
{
    private static readonly LedgerRef Ref = new(Guid.Parse("01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d"));

    private static LedgerRegistry Registry(string? configured = null) => new(new SqlProviderOptions { LedgerName = configured });

    private static GetLedgerResponse Ledger(string? name, params string[] aliases) =>
        new(Ref, name, aliases, DisplayName: null, Description: null, new DateTime(2026, 11, 26, 0, 0, 0, DateTimeKind.Utc));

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
    [InlineData("eu1", "prod")]
    public void The_name_rule_passes(string? configured, string? stored)
    {
        Registry(configured).Check(Ledger(stored, "old", "eu1"));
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
    public void The_name_rule_refuses_a_ledger_that_answers_to_other_names_and_says_what_to_do()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => Registry("beta").Check(Ledger("alpha", "old", "eu1")));

        Assert.Contains("'beta'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("'alpha'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains(Ref.ToString(), thrown.Message, StringComparison.Ordinal);
        Assert.Contains("old, eu1", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("Point the host at its own database", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("LedgerName", thrown.Message, StringComparison.Ordinal);
    }
}

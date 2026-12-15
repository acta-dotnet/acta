using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>Proves invalid provider settings are rejected before a host can boot.</summary>
public sealed class SqlProviderOptionsValidatorTests
{
    private static readonly SqlProviderOptionsValidator Validator = new();

    private static ValidateOptionsResult Validate(Action<SqlProviderOptions> mutate)
    {
        var options = ValidOptions();
        mutate(options);
        return Validator.Validate(name: null, options);
    }

    private static SqlProviderOptions ValidOptions() => new() { ConnectionString = "test" };

    private static ServiceProvider SqliteHost(Action<SqlProviderOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddActa(acta =>
            acta.UseSqlite(o =>
            {
                o.ConnectionString = "Data Source=:memory:";
                configure(o);
            })
        );
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Valid_options_pass()
    {
        var result = Validator.Validate(name: null, ValidOptions());
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_connection_string_fails(string connectionString)
    {
        var result = Validate(o => o.ConnectionString = connectionString);
        Assert.True(result.Failed);
        Assert.Contains("SqlProviderOptions.ConnectionString", result.FailureMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Acta")]
    [InlineData("acta-schema")]
    [InlineData("1acta")]
    public void Invalid_schema_fails(string schema)
    {
        var result = Validate(o => o.Schema = schema);
        Assert.True(result.Failed);
        Assert.Contains("Schema", result.FailureMessage);
    }

    [Fact]
    public void Overlong_schema_fails()
    {
        var result = Validate(o => o.Schema = "a" + new string('b', SqlIdentifierSyntax.BareIdentifierMaxLength));
        Assert.True(result.Failed);
        Assert.Contains("Schema", result.FailureMessage);
    }

    [Fact]
    public void DeadlockRetryAttempts_below_one_fails()
    {
        var result = Validate(o => o.Advanced.DeadlockRetryAttempts = 0);
        Assert.True(result.Failed);
        Assert.Contains("DeadlockRetryAttempts", result.FailureMessage);
    }

    [Fact]
    public void DeadlockRetryAttempts_of_one_passes()
    {
        var result = Validate(o => o.Advanced.DeadlockRetryAttempts = 1);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void DeadlockRetryAttempts_above_ceiling_fails()
    {
        var result = Validate(o => o.Advanced.DeadlockRetryAttempts = SqlProviderAdvancedOptions.MaxDeadlockRetryAttempts + 1);
        Assert.True(result.Failed);
        Assert.Contains("DeadlockRetryAttempts", result.FailureMessage);
    }

    [Fact]
    public void CommandTimeout_zero_fails()
    {
        var result = Validate(o => o.Advanced.CommandTimeout = TimeSpan.Zero);
        Assert.True(result.Failed);
        Assert.Contains("CommandTimeout", result.FailureMessage);
    }

    [Fact]
    public void CommandTimeout_negative_fails()
    {
        var result = Validate(o => o.Advanced.CommandTimeout = TimeSpan.FromSeconds(-1));
        Assert.True(result.Failed);
        Assert.Contains("CommandTimeout", result.FailureMessage);
    }

    [Fact]
    public void CommandTimeout_above_ado_net_limit_fails()
    {
        var result = Validate(o => o.Advanced.CommandTimeout = TimeSpan.FromSeconds((double)int.MaxValue + 1));
        Assert.True(result.Failed);
        Assert.Contains("CommandTimeout", result.FailureMessage);
    }

    [Fact]
    public void Advanced_section_binds_from_configuration()
    {
        var options = new SqlProviderOptions();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionString"] = "Data Source=:memory:",
                    ["Advanced:CommandTimeout"] = "00:01:15",
                    ["Advanced:DeadlockRetryAttempts"] = "8",
                }
            )
            .Build();
        config.Bind(options);

        Assert.Equal(TimeSpan.FromSeconds(75), options.Advanced.CommandTimeout);
        Assert.Equal(8, options.Advanced.DeadlockRetryAttempts);
        Assert.True(new SqlProviderOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("prod")]
    [InlineData("eu1")]
    [InlineData("eu-west-1")]
    [InlineData("prod-eu")]
    [InlineData("a12345678901234b")]
    public void A_ledger_name_passes(string ledgerName)
    {
        var result = Validate(o => o.LedgerName = ledgerName);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1prod")]
    [InlineData("-eu")]
    [InlineData("eu-")]
    [InlineData("a_b")]
    [InlineData("pro.d")]
    [InlineData("a12345678901234bc")]
    [InlineData("Prod")]
    public void A_name_that_is_not_a_ledger_name_fails_stating_the_rule(string ledgerName)
    {
        var result = Validate(o => o.LedgerName = ledgerName);
        Assert.True(result.Failed);
        Assert.Contains("SqlProviderOptions.LedgerName", result.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("[a-z](?:[a-z0-9-]{0,14}[a-z0-9])?", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void No_ledger_name_passes()
    {
        var result = Validate(o => o.LedgerName = null);
        Assert.True(result.Succeeded, result.FailureMessage);
    }

    [Fact]
    public void A_configured_ledger_name_is_trimmed_and_lowercased_before_it_is_checked()
    {
        using var provider = SqliteHost(static o => o.LedgerName = "  Prod1 ");

        Assert.Equal("prod1", provider.GetRequiredService<SqlProviderOptions>().LedgerName);
        Assert.Equal("prod1", provider.GetRequiredService<LedgerRegistry>().ConfiguredName);
    }

    [Fact]
    public void A_display_name_and_a_description_pass_up_to_their_columns_widths_and_fail_past_them_or_blank()
    {
        Assert.True(Validate(o => (o.DisplayName, o.Description) = (new string('d', 128), new string('n', 512))).Succeeded);
        Assert.True(Validate(o => (o.DisplayName, o.Description) = (null, null)).Succeeded);

        var wide = Validate(o => (o.DisplayName, o.Description) = (new string('d', 129), new string('n', 513)));
        Assert.Contains("SqlProviderOptions.DisplayName must be non-whitespace and at most 128 characters (129 given).", wide.Failures!);
        Assert.Contains("SqlProviderOptions.Description must be non-whitespace and at most 512 characters (513 given).", wide.Failures!);

        // Blank is refused, not read as unset.
        var blank = Validate(o => (o.DisplayName, o.Description) = ("", "  "));
        Assert.Contains(blank.Failures!, f => f.StartsWith("SqlProviderOptions.DisplayName ", StringComparison.Ordinal));
        Assert.Contains(blank.Failures!, f => f.StartsWith("SqlProviderOptions.Description ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_configured_display_name_and_description_are_trimmed_before_they_are_checked()
    {
        using var provider = SqliteHost(static o => (o.DisplayName, o.Description) = ("  EU West ", " Orders and billing\n"));

        var registry = provider.GetRequiredService<LedgerRegistry>();
        Assert.Equal(("EU West", "Orders and billing"), (registry.ConfiguredDisplayName, registry.ConfiguredDescription));
    }

    [Fact]
    public void A_configured_ledger_name_that_breaks_the_rule_fails_options_validation()
    {
        using var provider = SqliteHost(static o => o.LedgerName = " Eu- ");

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<SqlProviderOptions>>().Value);
        Assert.Contains("'eu-'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseSqlite_rejects_a_schema_that_begins_with_sqlite()
    {
        using var provider = SqliteHost(static o => o.Schema = "sqlite_jobs");

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOptions<SqlProviderOptions>>().Value);
        Assert.Contains("sqlite_", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseSqlite_takes_another_schema_as_another_prefix()
    {
        using var provider = SqliteHost(static o => o.Schema = "billing");

        Assert.Equal("billing", provider.GetRequiredService<SqlProviderOptions>().Schema);
    }

    [Fact]
    public void UseSqlite_defaults_the_schema_to_acta()
    {
        using var provider = SqliteHost(static _ => { });

        Assert.Equal("acta", provider.GetRequiredService<SqlProviderOptions>().Schema);
    }
}

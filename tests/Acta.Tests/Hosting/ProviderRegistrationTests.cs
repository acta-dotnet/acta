using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Hosting;

public sealed class ProviderRegistrationTests
{
    [Fact]
    public void Different_providers_fail_before_adding_a_mixed_graph()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.UseActa(builder =>
            {
                builder.UsePostgres(static _ => { });
                builder.UseSqlite(static _ => { });
            })
        );

        Assert.Contains("'Postgres'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'Sqlite'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("exactly one durable provider", exception.Message, StringComparison.Ordinal);
        Assert.Equal(DbProvider.Postgres, Assert.Single(ProviderInfos(services)).Provider);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IProviderBootstrap));
    }

    [Fact]
    public void Registering_the_same_provider_twice_fails_before_adding_duplicate_services()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.UseActa(builder =>
            {
                builder.UseSqlite(static _ => { });
                builder.UseSqlite(static _ => { });
            })
        );

        Assert.Contains("'Sqlite' is already registered", exception.Message, StringComparison.Ordinal);
        Assert.Contains("register 'Sqlite' again", exception.Message, StringComparison.Ordinal);
        Assert.Equal(DbProvider.Sqlite, Assert.Single(ProviderInfos(services)).Provider);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IProviderBootstrap));
    }

    [Fact]
    public void UseActa_rejects_multiple_provider_markers_that_bypass_provider_extensions()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.UseActa(builder =>
            {
                builder.Services.AddSingleton(new SelectedProvider(DbProvider.Postgres));
                builder.Services.AddSingleton(new SelectedProvider(DbProvider.Sqlite));
            })
        );

        Assert.Contains("requires exactly one durable provider", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Postgres, Sqlite", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_UseActa_on_one_collection_throws_before_its_callback_runs()
    {
        var services = new ServiceCollection();
        services.UseActa(static builder => builder.UseSqlite(static _ => { }));
        var registered = services.Count;
        var called = false;

        var exception = Assert.Throws<InvalidOperationException>(() => services.UseActa(_ => called = true));

        Assert.Contains("Configure everything in one UseActa call", exception.Message, StringComparison.Ordinal);
        Assert.False(called);
        Assert.Equal(registered, services.Count);
    }

    [Theory]
    [InlineData(DbProvider.Postgres)]
    [InlineData(DbProvider.SqlServer)]
    [InlineData(DbProvider.Sqlite)]
    public void The_connection_string_overload_sets_the_connection_string_and_runs_configure(DbProvider provider)
    {
        var options = Configured(provider, "Data Source=first", static o => o.Schema = "billing");

        Assert.Equal("Data Source=first", options.ConnectionString);
        Assert.Equal("billing", options.Schema);
    }

    [Theory]
    [InlineData(DbProvider.Postgres)]
    [InlineData(DbProvider.SqlServer)]
    [InlineData(DbProvider.Sqlite)]
    public void The_connection_string_alone_selects_the_provider(DbProvider provider)
    {
        var options = Configured(provider, "Data Source=first", configure: null);

        Assert.Equal("Data Source=first", options.ConnectionString);
        Assert.Equal(new SqlProviderOptions().Schema, options.Schema);
    }

    [Theory]
    [InlineData(DbProvider.Postgres)]
    [InlineData(DbProvider.SqlServer)]
    [InlineData(DbProvider.Sqlite)]
    public void A_connection_string_set_in_configure_wins(DbProvider provider) =>
        Assert.Equal(
            "Data Source=second",
            Configured(provider, "Data Source=first", static o => o.ConnectionString = "Data Source=second").ConnectionString
        );

    private static SqlProviderOptions Configured(DbProvider provider, string connectionString, Action<SqlProviderOptions>? configure)
    {
        var services = new ServiceCollection();
        services.UseActa(builder =>
            _ = provider switch
            {
                DbProvider.Postgres => builder.UsePostgres(connectionString, configure),
                DbProvider.SqlServer => builder.UseSqlServer(connectionString, configure),
                _ => builder.UseSqlite(connectionString, configure),
            }
        );
        using var built = services.BuildServiceProvider();
        return built.GetRequiredService<IOptions<SqlProviderOptions>>().Value;
    }

    private static IEnumerable<SelectedProvider> ProviderInfos(IServiceCollection services) =>
        services
            .Where(descriptor => descriptor.ServiceType == typeof(SelectedProvider))
            .Select(descriptor => Assert.IsType<SelectedProvider>(descriptor.ImplementationInstance));
}

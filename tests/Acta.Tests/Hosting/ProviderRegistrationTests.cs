using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Hosting;

public sealed class ProviderRegistrationTests
{
    [Fact]
    public void A_provider_of_another_version_than_the_engine_is_refused_naming_both()
    {
        // An assembly built as another version stands in for a provider package left behind.
        var other = typeof(Assert).Assembly;

        var exception = Assert.Throws<InvalidOperationException>(() => ActaProviderRegistration.EnsureSameVersion(other));

        Assert.Equal(
            $"{other.GetName().Name} {Release(other)} cannot run with Acta {Release(typeof(ActaProviderRegistration).Assembly)}: "
                + "reference the same version of every Acta package.",
            exception.Message
        );
    }

    [Theory]
    [InlineData("1.0.2", "1.0.2")]
    [InlineData("1.0.2+3905356191b6", "1.0.2")]
    // Two builds of one checkout differ in the label once a commit came between them.
    [InlineData("1.0.2-preview.17+3905356191b6", "1.0.2")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_release_is_the_version_without_its_label_and_commit(string? informationalVersion, string? release) =>
        Assert.Equal(release, ActaProviderRegistration.ReleaseOf(informationalVersion));

    [Fact]
    public void An_outbox_source_of_another_version_than_the_engine_is_refused_where_it_is_selected()
    {
        var source = new OutboxSourceBuilder("orders");
        var dialect = DispatchProxy.Create<ISqlDialect, DialectOfAnotherVersion>();

        Assert.Throws<InvalidOperationException>(() => source.SetStoreFactory(new OutboxSourceFactory("unused", dialect, "public")));

        Assert.Null(source.StoreFactory);
    }

    /// <summary>A dialect that says it ships in an assembly built as another version than the engine.</summary>
    public class DialectOfAnotherVersion : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == $"get_{nameof(ISqlDialect.ProviderAssembly)}"
                ? typeof(Assert).Assembly
                : throw new NotSupportedException(targetMethod.Name);
    }

    private static string? Release(Assembly assembly) =>
        ActaProviderRegistration.ReleaseOf(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    [Fact]
    public void Different_providers_fail_before_adding_a_mixed_graph()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddActa(builder =>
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
            services.AddActa(builder =>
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
    public void AddActa_rejects_multiple_provider_markers_that_bypass_provider_extensions()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddActa(builder =>
            {
                builder.Services.AddSingleton(new SelectedProvider(DbProvider.Postgres));
                builder.Services.AddSingleton(new SelectedProvider(DbProvider.Sqlite));
            })
        );

        Assert.Contains("requires exactly one durable provider", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Postgres, Sqlite", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_AddActa_on_one_collection_composes_onto_the_same_builder()
    {
        var services = new ServiceCollection();
        services.AddActa(static builder => builder.UseSqlite(static _ => { }));
        var called = false;

        services.AddActa(builder =>
        {
            called = true;
            builder.DoNotRetry<ArgumentException>();
        });

        Assert.True(called);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ActaBuilder));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IDbSession));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(WorkerRuntimeHost)
        );

        using var built = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.True(
            built.GetRequiredService<NonRetryableExceptions>().Matches(new ArgumentException(), "any-job", attemptCancelled: false)
        );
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
        services.AddActa(builder =>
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

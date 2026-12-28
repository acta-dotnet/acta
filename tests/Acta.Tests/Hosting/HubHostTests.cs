using Acta.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// A hub is a host that selects no provider and reaches other ledgers by their API alone. It starts and connects to
/// nothing, lists its lines, and refuses every call that would read or write a ledger of its own.
/// </summary>
public sealed class HubHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Lines(IActaBuilder j)
    {
        j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api"));
        j.AddLedger("apac", l => l.UseApi("https://apac.internal/acta/api"));
    }

    [Fact]
    public async Task A_hub_resolves_whole_with_no_provider_and_lists_its_lines()
    {
        await using var provider = Declare(Lines)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var jobs = provider.GetRequiredService<IJobs>();

        var all = await jobs.Ledger.ListAsync(new ListLedgersQuery(), Ct);
        var one = await jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: "us"), Ct);
        var none = await jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: "eu"), Ct);

        Assert.Null(jobs.Provider);
        Assert.Null(jobs.Ledger.Current);
        Assert.Equal("apac,us", string.Join(',', all.Items.Select(item => item.LedgerName)));
        Assert.DoesNotContain(all.Items, item => item.IsHome);
        Assert.Equal("https://us.internal/acta/api", Assert.Single(one.Items).ApiUrl);
        Assert.Empty(none.Items);
        Assert.Empty(provider.GetServices<IHostedService>());
        Assert.Null(provider.GetService<ISqlDialect>());
    }

    [Fact]
    public async Task A_call_on_a_hubs_own_ledger_throws_the_one_exception()
    {
        await using var provider = Declare(Lines).BuildServiceProvider();
        var jobs = provider.GetRequiredService<IJobs>();
        var job = JobLookup.ByRef(JobRef.New());
        Func<Task>[] calls =
        [
            () => jobs.ListAsync(new ListJobsQuery(), Ct),
            () => jobs.GetAsync(job, Ct),
            () => jobs.As("op").CancelAsync(job, ct: Ct),
            () => jobs.Schedules.ListAsync(new ListSchedulesQuery(), Ct),
            () => jobs.Calendars.ListAsync(new ListCalendarsQuery(), Ct),
            () => jobs.Tenants.ListAsync(new ListTenantsQuery(), Ct),
            () => jobs.Definitions.ListAsync(new ListDefinitionsQuery(), Ct),
            () => jobs.Workers.ListAsync(new ListWorkersQuery(), Ct),
            () => jobs.Alerts.ListAsync(new ListAlertsQuery(), Ct),
            () => jobs.Namespaces.ListAsync(new ListNamespacesQuery(), Ct),
            () => jobs.Sequences.NextAsync("invoice", Ct),
            () => jobs.Ledger.GetAsync(Ct),
            () => jobs.Ledger.ListEventsAsync(new ListEventsQuery(), Ct),
            () => jobs.Ledger.GetOverviewAsync(new GetOverviewQuery(), Ct),
        ];

        foreach (var call in calls)
        {
            var refused = await Assert.ThrowsAsync<LedgerRequiredException>(call);
            Assert.Equal(NoLedgerSession.Message, refused.Message);
        }
    }

    [Fact]
    public async Task A_hub_starts_and_stops_and_runs_nothing()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.ConfigureContainer(
            new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true })
        );
        Declare(Lines, into: builder.Services);
        using var host = builder.Build();

        await host.StartAsync(Ct);
        var hosted = host.Services.GetServices<IHostedService>().Select(service => service.GetType().FullName!);
        await host.StopAsync(Ct);

        Assert.DoesNotContain(hosted, name => name.StartsWith("Acta.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hub_runs_no_worker()
    {
        await using var provider = Declare(j =>
            {
                Lines(j);
                j.OverrideNamespace<TestJobs.TestJobsManifest>("payments").AddWorker<TestJobs.TestJobsManifest>();
            })
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var validation = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.Contains(
            "AddWorker for namespace 'payments' needs a ledger to run its jobs from",
            validation.Message,
            StringComparison.Ordinal
        );

        var refused = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IDbSession>());
        Assert.StartsWith(
            "AddWorker for namespace 'payments' needs a ledger to run its jobs from",
            refused.Message,
            StringComparison.Ordinal
        );
        Assert.Contains("j.UseSqlServer(...), j.UsePostgres(...), or j.UseSqlite(...)", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A hub reaches ledgers by their API alone: a line with a provider, with a URL beside it or without, stops the host.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_hub_with_a_line_by_database_does_not_start(bool withApi)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.ConfigureContainer(
            new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true })
        );
        Declare(
            j =>
            {
                Lines(j);
                j.AddLedger("analytics", l =>
                {
                    l.UseSqlite("Data Source=analytics.db");
                    if (withApi)
                    {
                        l.UseApi("https://analytics.internal/acta/api");
                    }
                });
            },
            into: builder.Services
        );
        using var host = builder.Build();

        var validation = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));
        Assert.Contains("AddLedger(\"analytics\", ...) reaches a ledger by its database", validation.Message, StringComparison.Ordinal);

        var refused = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<IDbSession>());
        Assert.StartsWith("AddLedger(\"analytics\", ...) reaches a ledger by its database", refused.Message, StringComparison.Ordinal);
        Assert.Contains("give the line l.UseApi(url) and no provider", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_with_only_lines_by_database_still_needs_its_own_provider()
    {
        await using var provider = Declare(j => j.AddLedger("analytics", l => l.UseSqlite("Data Source=analytics.db")))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var validation = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.Contains("AddActa requires a durable provider.", validation.Message, StringComparison.Ordinal);

        var refused = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IDbSession>());
        Assert.StartsWith("AddActa requires a durable provider.", refused.Message, StringComparison.Ordinal);
        Assert.Contains(
            "A host with no database of its own adds its ledgers with j.AddLedger(name, l => l.UseApi(url))",
            refused.Message,
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("migrate")]
    [InlineData("deploy")]
    [InlineData("list")]
    [InlineData("nonsense")]
    public async Task A_jobs_verb_on_a_hub_prints_one_line_and_exits_1(string verb)
    {
        await using var provider = Declare(Lines, cliArgs: [verb]).BuildServiceProvider();
        var host = Assert.IsType<CliCommandHost>(Assert.Single(provider.GetServices<IHostedService>()));
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await host.RunAsync(output, error, Ct);

        Assert.Equal(1, exit);
        Assert.Empty(output.ToString());
        Assert.Equal(NoLedgerSession.Message + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task Help_on_a_hub_prints_the_usage_and_exits_0()
    {
        await using var provider = Declare(Lines, cliArgs: ["help"]).BuildServiceProvider();
        var host = Assert.IsType<CliCommandHost>(Assert.Single(provider.GetServices<IHostedService>()));
        var output = new StringWriter();
        var error = new StringWriter();
        var usage = new StringWriter();
        CliOutput.WriteUsage(usage, []);

        var exit = await host.RunAsync(output, error, Ct);

        Assert.Equal(0, exit);
        Assert.Empty(error.ToString());
        Assert.Equal(usage.ToString(), output.ToString());
    }

    [Fact]
    public async Task For_on_a_hub_refuses_a_line_and_builds_nothing()
    {
        await using var provider = Declare(Lines).BuildServiceProvider();

        var refused = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IJobs>().For("us"));

        Assert.Contains("For calls a ledger's database", refused.Message, StringComparison.Ordinal);
    }

    private static IServiceCollection Declare(Action<IActaBuilder> declare, string[]? cliArgs = null, IServiceCollection? into = null)
    {
        var services = into ?? new ServiceCollection();
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => cliArgs;
        try
        {
            services.AddActa(j =>
            {
                declare(j);
                if (cliArgs is not null)
                {
                    j.AddCli();
                }
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        return services;
    }
}

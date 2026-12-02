// xUnit class fixture: one ActaTestHost per test class, like 801, for a durable multi-step job.

using Acta.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[assembly: Acta.JobNamespace("testing-durable")]

namespace Acta.Learn.TestingDurable;

public sealed class ActaHostFixture : IAsyncLifetime
{
    public IActaTestHost Host { get; private set; } = null!;

    // The job's dependencies, registered as services rather than kept in static fields the tests would share.
    public Warehouse Warehouse { get; } = new();

    public Payments Payments { get; } = new();

    public async ValueTask InitializeAsync()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

        Host = await ActaTestHost.StartAsync(
            (j, schema) =>
            {
                j.UseLocalDatabase(configuration, schema);
                j.AddWorker<TestingDurableJobs>();
            },
            new ActaTestHostOptions { ConfigureServices = services => services.AddSingleton(Warehouse).AddSingleton(Payments) }
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
        {
            await Host.DisposeAsync();
        }
    }
}

public abstract class ActaTestBase(ActaHostFixture acta) : IClassFixture<ActaHostFixture>
{
    protected IActaTestHost Host => acta.Host;

    protected IJobs Jobs => acta.Host.Jobs;

    protected Warehouse Warehouse => acta.Warehouse;

    protected Payments Payments => acta.Payments;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
}

// xUnit class fixture: one ActaTestHost per test class, every one of them on the schema SharedSchema names.

using Acta.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

[assembly: Acta.JobNamespace("one-schema")]

namespace Acta.Learn.TestsInOneSchema;

// One schema name for the whole test run, made once, in the shape of the test host's own default.
public static class SharedSchema
{
    public static string Name { get; } = "acta_test_" + Guid.NewGuid().ToString("N")[..12];
}

public sealed class ActaHostFixture : IAsyncLifetime
{
    public IActaTestHost Host { get; private set; } = null!;

    public string Namespace { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

        // learn: 1. Give this class a namespace of its own
        // The fixture makes a new name and runs the manifest's jobs under it. The host's worker runs there, and its
        // generated calls and inputs enqueue there.
        Namespace = $"tests-{Guid.NewGuid():N}";
        Host = await ActaTestHost.StartAsync(
            (j, schema) =>
            {
                j.UseLocalDatabase(configuration, schema);
                j.OverrideNamespace<OneSchemaJobs>(Namespace);
                j.AddWorker<OneSchemaJobs>();
            },
            // learn: end
            // learn: 2. Hand every class the same schema
            // `SharedSchema.Name` is one schema name for the whole run. The first host to start migrates the schema,
            // and the others find it migrated.
            new ActaTestHostOptions { Schema = SharedSchema.Name }
        );
        // learn: end
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
        {
            await Host.DisposeAsync();
        }
    }
}

// Base for the test classes: each class gets a fixture of its own, so a host and a namespace of its own.
public abstract class ActaTestBase(ActaHostFixture acta) : IClassFixture<ActaHostFixture>
{
    protected string Namespace => acta.Namespace;

    protected IActaTestHost Host => acta.Host;

    protected IJobs Jobs => acta.Host.Jobs;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
}

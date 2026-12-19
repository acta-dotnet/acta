using Acta.Postgres;
using Acta.Sqlite;
using Acta.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Acta.Verify;

internal static class RuntimeHost
{
    /// <summary>The namespaces a load trial spreads its workers and roots over, in turn.</summary>
    public static readonly string[] LoadNamespaces = ["verify", "verify-2", "verify-3", "verify-4"];
    private static readonly string[] CrossNamespaces = ["verify", "verify-other"];
    private static readonly string[] AllNamespaces = [.. LoadNamespaces, "verify-other"];

    public static async Task<IHost> StartAsync(
        string provider,
        string connection,
        string schema,
        bool worker,
        bool migrate,
        CancellationToken ct,
        StoreInjection? injection = null,
        EffectService? effects = null,
        int? executors = null,
        int? heartbeatSeconds = null,
        string? workerNamespace = null,
        ParityRecorder? parity = null
    )
    {
        if (!worker && migrate)
        {
            using var registration = await StartAsync(provider, connection, schema, true, true, ct, effects: effects, parity: parity);
            await registration.StopAsync(ct);
            migrate = false;
        }
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_ => effects is null ? new EffectClient() : new EffectClient(effects.Endpoint, effects.Token));
        builder.Services.AddSingleton(parity ?? ParityRecorder.Inactive);
        builder.Services.AddActa(j =>
        {
            switch (Protocol.Dialect(provider))
            {
                case "sqlite":
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = connection;
                        o.MigrateOnStartup = migrate;
                    });
                    break;
                case "pg":
                    j.UsePostgres(o =>
                    {
                        o.ConnectionString = connection;
                        o.Schema = schema;
                        o.MigrateOnStartup = migrate;
                    });
                    break;
                case "mssql":
                    j.UseSqlServer(o =>
                    {
                        o.ConnectionString = connection;
                        o.Schema = schema;
                        o.MigrateOnStartup = migrate;
                    });
                    break;
                default:
                    throw new ArgumentException("Unknown provider.");
            }
            if (injection is not null)
            {
                j.Services.Replace(
                    ServiceDescriptor.Singleton<IDbSession>(sp => new InstrumentedSession(
                        sp.GetRequiredService<DbSession>(),
                        injection,
                        sp.GetRequiredService<EffectClient>()
                    ))
                );
            }
            if (Environment.GetEnvironmentVariable("ACTA_VERIFY_SUPPRESS_WAKEUP") == "1")
            {
                j.Services.Replace(ServiceDescriptor.Singleton<IWorkerWakeup>(new SuppressedWakeup()));
            }
            j.ConfigureOptions(o =>
            {
                if (executors is { } executorCount)
                {
                    o.MaxConcurrentExecutors = executorCount;
                }
                if (heartbeatSeconds is { } heartbeat)
                {
                    o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(heartbeat);
                }
                o.ContractDriftMode = ContractDriftMode.Fail;
                if (Environment.GetEnvironmentVariable("ACTA_VERIFY_FIXTURE") is { } fixture)
                {
                    o.DeploymentVersion = "verify-fixture-" + fixture;
                }
            });
            j.UseJsonPayloads(WorkJson.Default);
            if (worker)
            {
                var namespaces =
                    workerNamespace is null ? AllNamespaces
                    : workerNamespace == "verify-cross" ? CrossNamespaces
                    : [workerNamespace];
                foreach (var ns in namespaces)
                {
                    if (ns == "verify" && Environment.GetEnvironmentVariable("ACTA_VERIFY_FIXTURE") == "incompatible")
                    {
                        j.AddWorker<IncompatibleFixtureJobs>();
                    }
                    else if (ns == "verify" && Environment.GetEnvironmentVariable("ACTA_VERIFY_OUTBOX_SOURCE") is { } source)
                    {
                        j.AddWorker<VerifyJobs>(w => w.AddOutboxRelay("verify-source", o => o.UseSqlite(source)));
                    }
                    else if (ns == "verify-other")
                    {
                        j.AddWorker<VerifyOtherJobs>();
                    }
                    else if (ns == "verify-2")
                    {
                        j.AddWorker<VerifySecondJobs>();
                    }
                    else if (ns == "verify-3")
                    {
                        j.AddWorker<VerifyThirdJobs>();
                    }
                    else if (ns == "verify-4")
                    {
                        j.AddWorker<VerifyFourthJobs>();
                    }
                    else
                    {
                        j.OverrideNamespace<VerifyJobs>(ns).AddWorker<VerifyJobs>();
                    }
                }
            }
        });
        var host = builder.Build();
        try
        {
            // A worker start writes no definition or schedule. A worker process here brings its own (a fixture's jobs,
            // the relay's sys.outbox), so it deploys them first, as a start under MigrateOnStartup does.
            if (worker && !migrate)
            {
                await host.Services.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);
            }

            await host.StartAsync(ct);
            return new RuntimeLease(host);
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    private sealed class RuntimeLease(IHost inner) : IHost
    {
        private int _disposed;
        public IServiceProvider Services => inner.Services;

        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken = default) => inner.StopAsync(cancellationToken);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                inner.StopAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            finally
            {
                inner.Dispose();
            }
        }
    }

    /// <summary>The verify jobs declared under <c>verify-other</c>: a container runs one manifest type in one namespace.</summary>
    private sealed class VerifyOtherJobs : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = VerifyJobs.Descriptors with { JobNamespace = "verify-other" };
    }

    /// <summary>The verify jobs declared under <c>verify-2</c>, for the same reason.</summary>
    private sealed class VerifySecondJobs : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = VerifyJobs.Descriptors with { JobNamespace = "verify-2" };
    }

    /// <summary>The verify jobs declared under <c>verify-3</c>, for the same reason.</summary>
    private sealed class VerifyThirdJobs : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = VerifyJobs.Descriptors with { JobNamespace = "verify-3" };
    }

    /// <summary>The verify jobs declared under <c>verify-4</c>, for the same reason.</summary>
    private sealed class VerifyFourthJobs : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = VerifyJobs.Descriptors with { JobNamespace = "verify-4" };
    }
}

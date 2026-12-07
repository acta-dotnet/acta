using System.Globalization;
using Acta.Sqlite;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// The production hosted service's own lifecycle, against a throwaway SQLite file: what
/// <c>WorkerRuntimeHost</c> promises callers is an ordering (every provider bootstrap finishes before
/// any worker touches the catalog) and a pair of durable marks (a worker row that exists Active after
/// start and lands Stopped after a clean stop). An extra bootstrap registered beside the provider's
/// reads the catalog as it runs, so the ordering is read from the database rather than from a spy's
/// call sequence.
/// </summary>
public sealed class WorkerRuntimeHostStartupTests
{
    private const string WorkerNamespace = "host-startup";

    [Fact]
    public async Task Start_initializes_the_catalog_after_every_bootstrap_and_stop_marks_the_worker_stopped()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-host-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;

        try
        {
            CatalogReadingBootstrap? extra = null;
            var services = new ServiceCollection();
            services.UseActa(j =>
            {
                j.UseSqlite(o =>
                {
                    o.ConnectionString = connectionString;
                    o.MigrateOnStartup = true;
                });
                j.OverrideNamespace<TestJobs.TestJobsManifest>(WorkerNamespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
                j.Services.AddSingleton<IProviderBootstrap>(_ => extra = new CatalogReadingBootstrap(connectionString));
            });
            // The framework's recurring slots would be claimable while the loop runs; this test is about
            // the host's edges, not about what it executes.
            services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);

            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var host = Assert.IsType<WorkerRuntimeHost>(Assert.Single(provider.GetServices<IHostedService>()));

            await host.StartAsync(ct);

            Assert.NotNull(extra);
            Assert.Equal(0, extra!.WorkersWhenItRan);
            Assert.True(await CountAsync(connectionString, "definitions", ct) > 0, "startup registered no definitions.");
            Assert.Equal(WorkerStatusCode.Active, await WorkerStatusAsync(connectionString, ct));

            await host.StopAsync(ct);

            Assert.Equal(WorkerStatusCode.Stopped, await WorkerStatusAsync(connectionString, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    [Fact]
    public async Task Start_without_MigrateOnStartup_deploys_nothing_and_refuses_until_a_deploy_ran()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-host-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(connectionString, ct: ct);
            var services = new ServiceCollection();
            services.UseActa(j =>
            {
                j.UseSqlite(o => o.ConnectionString = connectionString);
                j.OverrideNamespace<TestJobs.TestJobsManifest>(WorkerNamespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            });
            services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var host = Assert.IsType<WorkerRuntimeHost>(Assert.Single(provider.GetServices<IHostedService>()));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(ct));

            Assert.Contains("jobs deploy", ex.Message, StringComparison.Ordinal);
            Assert.Equal(0, await CountAsync(connectionString, "definitions", ct));
            Assert.Equal(0, await CountAsync(connectionString, "workers", ct));

            // What the deploy step does; the same host then starts.
            await provider.GetRequiredService<CatalogDeployer>().DeployAsync(force: false, dryRun: false, ct);
            await host.StartAsync(ct);

            Assert.Equal(WorkerStatusCode.Active, await WorkerStatusAsync(connectionString, ct));
            await host.StopAsync(ct);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    // A stop whose Draining stamp outlives the shutdown deadline logs that it went over budget. A sink that throws on
    // that line must not end the stop before the hard stop cancels the worker's loops.
    [Fact]
    public async Task A_stop_past_its_deadline_cancels_the_workers_when_the_log_sink_throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-host-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
        var writes = new SqliteDialect().OwnedWriteQueue(connectionString);
        var holdingWrites = false;

        try
        {
            using var logging = new LoggerFactory([new ThrowingLoggerProvider()]);
            var services = new ServiceCollection();
            services.UseActa(j =>
            {
                j.UseSqlite(o =>
                {
                    o.ConnectionString = connectionString;
                    o.MigrateOnStartup = true;
                });
                j.OverrideNamespace<TestJobs.TestJobsManifest>(WorkerNamespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            });
            services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
            services.AddSingleton(logging.CreateLogger<WorkerRuntimeHost>());
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var host = Assert.IsType<WorkerRuntimeHost>(Assert.Single(provider.GetServices<IHostedService>()));
            await host.StartAsync(ct);

            // Every owned write waits behind the held queue, so the Draining stamp is still waiting when the deadline passes.
            await writes.WaitAsync(ct);
            holdingWrites = true;
            using var shutdown = new CancellationTokenSource();
            var stop = host.StopAsync(shutdown.Token);
            await shutdown.CancelAsync();
            await stop;

            var loops = host.ExecuteTask!;
            await Task.WhenAny(loops, Task.Delay(TimeSpan.FromSeconds(30), ct));
            Assert.True(loops.IsCompleted, "the stop never cancelled the worker's loops.");
        }
        finally
        {
            if (holdingWrites)
            {
                writes.Release();
            }
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    /// <summary>
    /// Counts the worker rows it can see when the host runs it. Registered after the provider's own
    /// bootstrap, so the schema exists by then and a non-zero count would mean a worker initialized
    /// before the bootstrap chain finished.
    /// </summary>
    private sealed class CatalogReadingBootstrap(string connectionString) : IProviderBootstrap
    {
        public int WorkersWhenItRan { get; private set; } = -1;

        public async Task RunAsync(CancellationToken ct) => WorkersWhenItRan = await CountAsync(connectionString, "workers", ct);
    }

    private static async Task<int> CountAsync(string connectionString, string table, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM main.acta_{table} t JOIN main.acta_namespaces n ON n.namespace_id = t.namespace_id WHERE n.namespace_name = @namespace;";
        command.Parameters.AddWithValue("@namespace", WorkerNamespace);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<WorkerStatusCode> WorkerStatusAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT w.worker_status_code FROM main.acta_workers w JOIN main.acta_namespaces n ON n.namespace_id = w.namespace_id"
            + " WHERE n.namespace_name = @namespace;";
        command.Parameters.AddWithValue("@namespace", WorkerNamespace);
        var status = await command.ExecuteScalarAsync(ct);
        Assert.NotNull(status);
        return (WorkerStatusCode)Convert.ToByte(status, CultureInfo.InvariantCulture);
    }
}

using Acta.Testing;
using Acta.Tests.AspNetCore;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// Embedded hostless <see cref="ActaHost"/>, <c>UseSqliteFile</c>, <c>JobsOptions.EnvironmentName</c> DI binding,
/// opt-in <c>AddCli</c>, and <see cref="IActaTestHost"/> <c>DrainAsync</c>/<c>RunToCompletionAsync</c>.
/// </summary>
public sealed class ActaHostTests
{
    private const string Namespace = "host-dx";

    [Fact]
    public async Task OpenSqliteAsync_runs_file_backed_worker_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "app.db");
        try
        {
            await using (
                var host = await ActaHost.OpenSqliteAsync(
                    filePath,
                    j =>
                    {
                        j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                        j.AddWorker<TestJobs.TestJobsManifest>();
                        j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
                    },
                    ct: ct
                )
            )
            {
                var handle = await host.Jobs.EnqueueAsync(new TestJobs.AddNumbers(19, 23), o => o.JobNamespace(Namespace), ct);
                var outcome = await handle.WaitAsync<TestJobs.AddNumbersResult>(TimeSpan.FromSeconds(15), ct);
                Assert.True(outcome.Succeeded);
                Assert.Equal(42, outcome.ValueOrThrow().Sum);
            }

            Assert.True(File.Exists(filePath));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            SqliteDialect.RemoveWriteQueue(new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OpenSqliteEphemeralAsync_starts_runs_and_stops_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: ct
        );

        var handle = await host.Jobs.EnqueueAsync(new TestJobs.AddNumbers(4, 5), o => o.JobNamespace(Namespace), ct);
        var outcome = await handle.WaitAsync<TestJobs.AddNumbersResult>(TimeSpan.FromSeconds(15), ct);
        Assert.Equal(9, outcome.ValueOrThrow().Sum);
        await host.StopAsync(ct);
        await host.StopAsync(ct);
    }

    [Fact]
    public void JobsOptions_binds_EnvironmentName_from_IHostEnvironment_unless_set_explicitly()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment("Staging"));
        services.AddActa(j => j.UseSqliteEphemeral());
        using var provider = services.BuildServiceProvider();
        Assert.Equal("Staging", provider.GetRequiredService<IOptions<JobsOptions>>().Value.EnvironmentName);

        var explicitServices = new ServiceCollection();
        explicitServices.AddSingleton<IHostEnvironment>(new FakeHostEnvironment("Staging"));
        explicitServices.AddActa(j => j.UseSqliteEphemeral().ConfigureOptions(o => o.EnvironmentName = "Production"));
        using var explicitProvider = explicitServices.BuildServiceProvider();
        Assert.Equal("Production", explicitProvider.GetRequiredService<IOptions<JobsOptions>>().Value.EnvironmentName);

        var clearedServices = new ServiceCollection();
        clearedServices.AddSingleton<IHostEnvironment>(new FakeHostEnvironment("Staging"));
        clearedServices.AddActa(j => j.UseSqliteEphemeral().ConfigureOptions(o => o.EnvironmentName = null));
        using var clearedProvider = clearedServices.BuildServiceProvider();
        Assert.Null(clearedProvider.GetRequiredService<IOptions<JobsOptions>>().Value.EnvironmentName);
    }

    [Fact]
    public void Cli_is_opt_in_and_AddCli_enables_cli_command_host_takeover()
    {
        var previous = ActaServiceCollectionExtensions.CliArgsOverride.Value;
        ActaServiceCollectionExtensions.CliArgsOverride.Value = static () => ["status"];
        try
        {
            var defaultServices = new ServiceCollection();
            defaultServices.AddActa(j => j.UseSqliteEphemeral());
            Assert.DoesNotContain(defaultServices, d => d.ImplementationType == typeof(CliCommandHost));
            Assert.Contains(defaultServices, d => d.ImplementationType == typeof(WorkerRuntimeHost));

            var cliServices = new ServiceCollection();
            cliServices.AddActa(j => j.UseSqliteEphemeral().AddCli());
            Assert.Contains(cliServices, d => d.ImplementationType == typeof(CliCommandHost));
            Assert.DoesNotContain(cliServices, d => d.ImplementationType == typeof(WorkerRuntimeHost));
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = previous;
        }
    }

    // A host without AddCli() starts its workers whatever its arguments, so a verb it was started with would be lost
    // without a word. The line names the verb and not its arguments, which can carry a signal's value.
    [Fact]
    public async Task A_host_without_AddCli_started_with_a_jobs_verb_warns_that_the_verb_is_ignored()
    {
        var ct = TestContext.Current.CancellationToken;
        var previous = ActaServiceCollectionExtensions.CliArgsOverride.Value;
        ActaServiceCollectionExtensions.CliArgsOverride.Value = static () => ["signal", "job_1", "approved", "--value", "42"];
        try
        {
            var log = new RecordingLoggerProvider();
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(log));
            services.AddActa(j => j.UseSqliteEphemeral());
            await using var provider = services.BuildServiceProvider();
            var host = provider.GetServices<IHostedService>().OfType<WorkerRuntimeHost>().Single();

            await host.StartAsync(ct);
            await host.StopAsync(ct);

            var warning = Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning);
            Assert.Equal(
                "Acta: started with 'jobs signal', but the app does not call AddCli() in AddActa: the arguments are ignored and "
                    + "the workers start.",
                warning.Message
            );
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = previous;
        }
    }

    [Fact]
    public async Task TestHost_DrainAsync_and_RunToCompletionAsync_drive_jobs_and_children()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ActaTestHost.StartAsync(
            (j, _) =>
            {
                j.UseSqliteEphemeral();
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
            },
            new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
            ct
        );

        var a = await host.Jobs.EnqueueAsync(new TestJobs.AddNumbers(1, 2), o => o.JobNamespace(Namespace), ct);
        var b = await host.Jobs.EnqueueAsync(new TestJobs.AddNumbers(3, 4), o => o.JobNamespace(Namespace), ct);
        Assert.Equal(2, await host.DrainAsync(maxTicks: 2, ct: ct));
        Assert.Equal(0, await host.DrainAsync(ct: ct));
        Assert.Equal(3, (await host.Jobs.GetResultAsync<TestJobs.AddNumbersResult>(a, ct)).Sum);
        Assert.Equal(7, (await host.Jobs.GetResultAsync<TestJobs.AddNumbersResult>(b, ct)).Sum);

        // Parent that fans out 3 children and waits for all settles in one RunToCompletionAsync call.
        var parent = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(Namespace, "job-parent-many", JobPayload.None), ct);
        var settled = await host.RunToCompletionAsync(parent, ct: ct);
        Assert.Equal(JobStatus.Succeeded, settled.Status);
        Assert.Equal(12, (await host.Jobs.GetResultAsync<TestJobs.ChildEchoResult>(parent, ct)).Doubled);
    }

    [Fact]
    public async Task StartAsync_cancellation_token_bounds_startup_only_and_cancelling_it_keeps_workers_alive()
    {
        var ct = TestContext.Current.CancellationToken;
        using var startCts = new CancellationTokenSource();
        await using var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: startCts.Token
        );

        // Cancelling the startup token after StartAsync returns must NOT stop the running workers.
        await startCts.CancelAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);

        var handle = await host.Jobs.EnqueueAsync(new TestJobs.AddNumbers(11, 31), o => o.JobNamespace(Namespace), ct);
        var outcome = await handle.WaitAsync<TestJobs.AddNumbersResult>(TimeSpan.FromSeconds(15), ct);
        Assert.True(outcome.Succeeded);
        Assert.Equal(42, outcome.ValueOrThrow().Sum);
    }

    [Fact]
    public async Task DisposeAsync_waits_for_an_in_flight_StopAsync_drain_before_disposing_services()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: ct
        );

        var handle = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(Namespace, "chaos-holding", JobPayload.None), ct);
        try
        {
            await TestJobs.ChaosProbes.WaitStartedAsync(handle.JobId, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

            var stopTask = host.StopAsync(CancellationToken.None);
            var disposeTask = host.DisposeAsync().AsTask();

            // While the handler is still running inside StopAsync's drain, DisposeAsync must NOT finish early.
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            Assert.False(stopTask.IsCompleted);
            Assert.False(disposeTask.IsCompleted);

            TestJobs.ChaosProbes.Release(handle.JobId);
            await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(30), ct);

            // The stop drained the handler: one that found no drain to wait for cancels it, however early the stop came.
            Assert.False(TestJobs.ChaosProbes.WaitCancelledAsync(handle.JobId, ct).IsCompleted);
        }
        finally
        {
            TestJobs.ChaosProbes.Release(handle.JobId);
            TestJobs.ChaosProbes.Reset(handle.JobId);
        }
    }

    [Fact]
    public async Task DisposeAsync_timeout_cancels_drain_and_completes_cleanly_under_concurrent_StopAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: ct
        );
        host.DisposeTimeout = TimeSpan.FromMilliseconds(150);

        var handle = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(Namespace, "chaos-holding", JobPayload.None), ct);
        try
        {
            await TestJobs.ChaosProbes.WaitStartedAsync(handle.JobId, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);

            // Unbounded StopAsync races with DisposeAsync's timeout; DisposeAsync must cancel the shared drain and
            // wait for DrainCoreAsync to finish before disposing _lifetimeCts / _services (no ObjectDisposedException).
            var stopTask = host.StopAsync(CancellationToken.None);
            var disposeTask = host.DisposeAsync().AsTask();

            await Task.WhenAll(stopTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        finally
        {
            TestJobs.ChaosProbes.Release(handle.JobId);
            TestJobs.ChaosProbes.Reset(handle.JobId);
        }
    }

    [Fact]
    public async Task Solo_DisposeAsync_timeout_cancels_drain_and_exits_without_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: ct
        );
        host.DisposeTimeout = TimeSpan.FromMilliseconds(150);

        var handle = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(Namespace, "chaos-holding", JobPayload.None), ct);
        try
        {
            await TestJobs.ChaosProbes.WaitStartedAsync(handle.JobId, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        finally
        {
            TestJobs.ChaosProbes.Release(handle.JobId);
            TestJobs.ChaosProbes.Reset(handle.JobId);
        }
    }

    [Fact]
    public async Task StopAsync_timeout_cancels_shared_drain_so_subsequent_StopAsync_completes_promptly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: ct
        );

        var handle = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(Namespace, "chaos-holding", JobPayload.None), ct);
        try
        {
            await TestJobs.ChaosProbes.WaitStartedAsync(handle.JobId, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);

            using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.StopAsync(stopCts.Token));

            // StopAsync's timeout must have canceled the shared drain CTS so a subsequent unbounded StopAsync
            // finishes promptly without hanging on the held handler.
            await host.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            TestJobs.ChaosProbes.Release(handle.JobId);
            TestJobs.ChaosProbes.Reset(handle.JobId);
        }
    }

    [Fact]
    public async Task StopAsync_surfaces_and_logs_background_runtime_fault()
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new CapturingLogger();
        await using var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            services =>
            {
                services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(new SingleLoggerFactory(logger));
                services.AddSingleton<IWorkerWakeup>(new ThrowingWakeup());
            },
            ct: ct
        );

        // The host records the fault before it logs it, so the log line is the one to wait for.
        bool FaultLogged() =>
            logger.Entries.Any(e =>
                e.Level == Microsoft.Extensions.Logging.LogLevel.Error
                && e.Message.Contains("background worker runtime faulted", StringComparison.Ordinal)
            );
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!FaultLogged() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, ct);
        }

        Assert.True(FaultLogged());
        Assert.NotNull(host.RuntimeFault);
        Assert.Contains("wakeup-fault", host.RuntimeFault!.Message, StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StopAsync(ct));
        Assert.Contains("wakeup-fault", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestHost_DrainAsync_ignores_due_work_in_unregistered_namespaces()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-drain-scope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "shared.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
        try
        {
            // Seed a due Ready job in namespace "other-ns".
            await using (
                var other = await ActaTestHost.StartAsync(
                    (j, _) =>
                    {
                        j.UseSqlite(o =>
                        {
                            o.ConnectionString = cs;
                            o.MigrateOnStartup = true;
                        });
                        j.OverrideNamespace<TestJobs.TestJobsManifest>("other-ns");
                        j.AddWorker<TestJobs.TestJobsManifest>();
                    },
                    new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                    ct
                )
            )
            {
                await other.Jobs.EnqueueAsync(new TestJobs.AddNumbers(1, 1), o => o.JobNamespace("other-ns"), ct);
            }

            // A second host registered only for "mine-ns" must drain its own namespace cleanly without tripping on "other-ns".
            await using var mine = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = cs;
                        o.MigrateOnStartup = true;
                    });
                    j.OverrideNamespace<TestJobs.TestJobsManifest>("mine-ns");
                    j.AddWorker<TestJobs.TestJobsManifest>();
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );

            var handle = await mine.Jobs.EnqueueAsync(new TestJobs.AddNumbers(20, 22), o => o.JobNamespace("mine-ns"), ct);
            Assert.Equal(1, await mine.DrainAsync(ct: ct));
            Assert.Equal(42, (await mine.Jobs.GetResultAsync<TestJobs.AddNumbersResult>(handle, ct)).Sum);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            SqliteDialect.RemoveWriteQueue(cs);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class ThrowingWakeup : IWorkerWakeup
    {
        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            throw new InvalidOperationException("wakeup-fault");
    }

    private sealed class SingleLoggerFactory(Microsoft.Extensions.Logging.ILogger logger) : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => logger;

        public void Dispose() { }
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<(
            Microsoft.Extensions.Logging.LogLevel Level,
            string Message
        )> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Acta.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

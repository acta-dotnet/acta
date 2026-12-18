using System.Collections.Concurrent;
using System.Globalization;
using Acta.Postgres;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// Composable <c>services.AddActa(...)</c>, getter-only <see cref="IJobContextAccessor"/>, programmatic
/// <see cref="ActaHostExtensions.MigrateActaAsync(IHost, bool, CancellationToken)"/> /
/// <see cref="ActaHostExtensions.DeployActaAsync(IHost, bool, bool, CancellationToken)"/>, and startup/deploy warning logs.
/// </summary>
public sealed class ComposableAddActaAndDeployTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Composable_AddActa_accumulates_workers_before_and_after_provider_with_single_session_descriptor()
    {
        var services = new ServiceCollection();
        services.AddActa(j => j.AddWorker<AlphaManifest>());
        services.AddActa(j => j.AddWorker<BetaManifest>());
        services.AddActa(j => j.UseSqlite("Data Source=:memory:"));
        services.AddActa(j => j.AddWorker<GammaManifest>());

        Assert.Single(services, d => d.ServiceType == typeof(IDbSession));
        Assert.Single(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerRuntimeHost));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        provider.GetRequiredService<IStartupValidator>().Validate();

        var namespaces = provider.GetServices<WorkerRuntime>().Select(w => w.WorkerNamespaceName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["alpha", "beta", "gamma"], namespaces);

        var channels = provider.GetRequiredService<AlertChannelRegistry>();
        Assert.True(channels.IsConfigured("alpha", "default"));
        Assert.True(channels.IsConfigured("beta", "default"));
        Assert.True(channels.IsConfigured("gamma", "default"));
    }

    [Fact]
    public async Task Composable_AddActa_accumulates_overrides_behaviors_DoNotRetry_and_ledgers()
    {
        var services = new ServiceCollection();
        var log = new List<string>();
        services.AddSingleton(log);

        services.AddActa(j =>
            j.AddWorker<AlphaManifest>()
                .AddPipelineBehavior<FirstBehavior>()
                .DoNotRetry<ArgumentException>()
                .AddLedger("eu", l => l.UseSqlite("Data Source=eu.db"))
        );
        services.AddActa(j =>
            j.OverrideNamespace<AlphaManifest>("alpha-eu")
                .AddPipelineBehavior<SecondBehavior>()
                .DoNotRetry<FormatException>()
                .AddLedger("us", l => l.UseSqlite("Data Source=us.db"))
        );
        services.AddActa(j => j.UseSqlite("Data Source=:memory:"));

        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        provider.GetRequiredService<IStartupValidator>().Validate();

        Assert.Equal(["alpha-eu"], provider.GetServices<WorkerRuntime>().Select(r => r.WorkerNamespaceName));

        var nonRetryable = provider.GetRequiredService<NonRetryableExceptions>();
        Assert.True(nonRetryable.Matches(new ArgumentException(), "any-job", attemptCancelled: false));
        Assert.True(nonRetryable.Matches(new FormatException(), "any-job", attemptCancelled: false));

        var peers = provider.GetRequiredService<PeerLedgers>();
        Assert.Equal(["eu", "us"], peers.Lines.Keys.Order(StringComparer.Ordinal));

        using var scope = provider.CreateScope();
        var pipeline = provider.GetRequiredService<JobBehaviorPipeline>();
        var chain = pipeline.Build(
            scope.ServiceProvider,
            new object(),
            ctx: null!,
            () =>
            {
                log.Add("handler");
                return new ValueTask<JobHandlerOutput>(new JobHandlerOutput(false, null));
            },
            Ct
        );
        await chain();

        Assert.Equal(["first-pre", "second-pre", "handler", "second-post", "first-post"], log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Composable_AddActa_reconciles_CliCommandHost_regardless_of_AddCli_call_order(bool cliFirst)
    {
        var services = new ServiceCollection();
        var previous = ActaServiceCollectionExtensions.CliArgsOverride.Value;
        ActaServiceCollectionExtensions.CliArgsOverride.Value = static () => ["status", "1"];
        try
        {
            if (cliFirst)
            {
                services.AddActa(j => j.UseSqlite("Data Source=:memory:").AddCli());
                services.AddActa(j => j.AddWorker<AlphaManifest>());
                services.AddActa(j => j.AddWorker<BetaManifest>());
            }
            else
            {
                services.AddActa(j => j.AddWorker<AlphaManifest>());
                services.AddActa(j => j.UseSqlite("Data Source=:memory:"));
                services.AddActa(j => j.AddWorker<BetaManifest>().AddCli());
            }
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = previous;
        }

        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(CliCommandHost));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerRuntimeHost));
        var invocation = Assert.IsType<CliInvocation>(
            Assert.Single(services, d => d.ServiceType == typeof(CliInvocation)).ImplementationInstance
        );
        Assert.Equal(["alpha", "beta"], invocation.Namespaces.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Composable_AddActa_keeps_CliCommandHost_in_its_first_position_ahead_of_later_hosted_services()
    {
        var services = new ServiceCollection();
        var previous = ActaServiceCollectionExtensions.CliArgsOverride.Value;
        ActaServiceCollectionExtensions.CliArgsOverride.Value = static () => ["status", "1"];
        try
        {
            services.AddActa(j => j.UseSqlite("Data Source=first.db").AddCli());
            services.AddHostedService<AfterCliHostedService>();
            services.PostConfigure<SqlProviderOptions>(o => o.ConnectionString = "Data Source=override.db");
            services.AddActa(j => j.AddWorker<AlphaManifest>());
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = previous;
        }

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();
        var cliIndex = hosted.IndexOf(typeof(CliCommandHost));
        var appIndex = hosted.IndexOf(typeof(AfterCliHostedService));
        Assert.True(cliIndex >= 0, "CliCommandHost should be registered.");
        Assert.True(appIndex >= 0, "AfterCliHostedService should be registered.");
        Assert.True(cliIndex < appIndex, "A later AddActa call must not move CliCommandHost behind application hosted services.");

        using var provider = services.BuildServiceProvider();
        var sqlOptions = provider.GetRequiredService<IOptions<SqlProviderOptions>>().Value;
        Assert.Contains("override.db", sqlOptions.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Mode=ReadOnly", sqlOptions.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class AfterCliHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void Composable_AddActa_rejects_duplicate_provider_worker_namespace_and_ledger_immediately()
    {
        var dupProvider = new ServiceCollection();
        dupProvider.AddActa(j => j.UsePostgres("Host=localhost;Database=a"));
        var providerEx = Assert.Throws<InvalidOperationException>(() => dupProvider.AddActa(j => j.UseSqlite("Data Source=b.db")));
        Assert.Contains("Postgres", providerEx.Message, StringComparison.Ordinal);

        var dupWorker = new ServiceCollection();
        dupWorker.AddActa(j => j.UseSqlite("Data Source=:memory:").AddWorker<AlphaManifest>());
        var workerEx = Assert.Throws<InvalidOperationException>(() => dupWorker.AddActa(j => j.AddWorker<AlphaDuplicateManifest>()));
        Assert.Contains("namespace 'alpha' is already registered", workerEx.Message, StringComparison.Ordinal);

        var dupLedger = new ServiceCollection();
        dupLedger.AddActa(j => j.UseSqlite("Data Source=:memory:").AddLedger("eu", l => l.UseSqlite("Data Source=eu1.db")));
        var ledgerEx = Assert.Throws<InvalidOperationException>(() =>
            dupLedger.AddActa(j => j.AddLedger("EU", l => l.UseSqlite("Data Source=eu2.db")))
        );
        Assert.Contains("ledger 'eu' is already registered", ledgerEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Composable_AddActa_allows_UseApi_and_AddWorker_before_UseSqlite_and_fails_when_provider_omitted()
    {
        var complete = new ServiceCollection();
        complete.AddActa(j => j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api")));
        complete.AddActa(j => j.AddWorker<AlphaManifest>());
        complete.AddActa(j =>
            j.UseSqlite(o =>
            {
                o.ConnectionString = "Data Source=:memory:";
                o.LedgerName = "eu";
            })
        );

        await using var completeProvider = complete.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        completeProvider.GetRequiredService<IStartupValidator>().Validate();
        Assert.Single(completeProvider.GetServices<IHostedService>().OfType<WorkerRuntimeHost>());
        Assert.Single(completeProvider.GetServices<WorkerRuntime>());

        var incomplete = new ServiceCollection();
        incomplete.AddActa(j => j.AddWorker<AlphaManifest>());
        await using var incompleteProvider = incomplete.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );

        var validation = Assert.Throws<OptionsValidationException>(() =>
            incompleteProvider.GetRequiredService<IStartupValidator>().Validate()
        );
        Assert.Contains("AddActa requires a durable provider.", validation.Message, StringComparison.Ordinal);
        var sessionEx = Assert.Throws<InvalidOperationException>(() => incompleteProvider.GetRequiredService<IDbSession>());
        Assert.StartsWith("AddActa requires a durable provider.", sessionEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IJobContextAccessor_is_getter_only_and_populates_attempt_scope()
    {
        var property = typeof(IJobContextAccessor).GetProperty(nameof(IJobContextAccessor.JobContext));
        Assert.NotNull(property);
        Assert.True(property!.CanRead);
        Assert.False(property.CanWrite);

        var services = new ServiceCollection();
        services.AddActa(j => j.UseSqlite("Data Source=:memory:"));
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );
        using (var scope = provider.CreateScope())
        {
            var accessor = scope.ServiceProvider.GetRequiredService<IJobContextAccessor>();
            var concrete = scope.ServiceProvider.GetRequiredService<JobContextAccessor>();
            Assert.Same(concrete, accessor);
            Assert.Null(accessor.JobContext);
        }

        await using var host = await ActaHost.OpenSqliteEphemeralAsync(
            j =>
            {
                j.OverrideNamespace<TestJobsManifest>("ctx-getter");
                j.AddWorker<TestJobsManifest>();
                j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            },
            ct: Ct
        );

        var handle = await host.Jobs.EnqueueAsync(
            new EnqueueJobRequest("ctx-getter", "context-probe", JobPayload.Json(new ContextProbe("hi"))),
            Ct
        );
        var outcome = await handle.WaitAsync<ContextProbeResult>(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(handle.JobId, outcome.ValueOrThrow().JobIdFromContext);
        Assert.Equal("context-probe", outcome.ValueOrThrow().JobNameFromContext);
    }

    [Fact]
    public async Task Host_MigrateActaAsync_applies_schema_and_catalog_without_AddCli_and_then_worker_runs()
    {
        var (dir, path, cs) = TempSqliteDb();
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddActa(j =>
            {
                j.UseSqlite(cs);
                j.OverrideNamespace<TestJobsManifest>("prog-migrate");
                j.AddWorker<TestJobsManifest>(w => w.OwnerTeam = "platform");
                j.ConfigureOptions(o =>
                {
                    o.DeploymentVersion = "1.0.0";
                    o.Advanced.RunSystemJobs = false;
                });
            });

            using var host = builder.Build();
            var migrated = await host.MigrateActaAsync(ct: Ct);
            Assert.False(migrated.DryRun);
            Assert.NotEmpty(migrated.AppliedMigrations);
            var migratedNs = Assert.Single(migrated.Namespaces);
            Assert.Equal("prog-migrate", migratedNs.NamespaceName);
            Assert.Equal("1.0.0", migratedNs.DeploymentVersion);
            Assert.False(migratedNs.IsOlder);
            Assert.NotEmpty(migratedNs.Added);

            Assert.Equal(0, await CountRowsAsync(cs, "workers", "prog-migrate"));
            Assert.True(await CountRowsAsync(cs, "definitions", "prog-migrate") > 0);

            await host.StartAsync(Ct);
            try
            {
                var jobs = host.Services.GetRequiredService<IJobs>();
                var handle = await jobs.EnqueueAsync(new AddNumbers(20, 22), o => o.JobNamespace("prog-migrate"), Ct);
                var outcome = await handle.WaitAsync<AddNumbersResult>(TimeSpan.FromSeconds(15), Ct);
                Assert.Equal(42, outcome.ValueOrThrow().Sum);
            }
            finally
            {
                await host.StopAsync(Ct);
            }
        }
        finally
        {
            CleanupSqlite(dir, path, cs);
        }
    }

    [Fact]
    public async Task Host_DeployActaAsync_supports_dryRun_force_and_throws_ContractDriftException_when_refused()
    {
        var (dir, path, cs) = TempSqliteDb();
        try
        {
            await SqliteMigrations.ApplyAsync(cs, ct: Ct);

            var initial = await ActaHost.DeployAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DurableNamesFirstManifest>("prog-deploy");
                    j.AddWorker<DurableNamesFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.0.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                ct: Ct
            );
            Assert.False(initial.DryRun);
            Assert.Empty(initial.AppliedMigrations);
            Assert.Equal(["add-numbers"], Assert.Single(initial.Namespaces).Added);

            var dryPreview = await ActaHost.DeployAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DurableNamesFirstManifest>("prog-deploy");
                    j.AddWorker<DurableNamesFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.1.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                dryRun: true,
                ct: Ct
            );
            Assert.True(dryPreview.DryRun);
            Assert.Equal("1.0.0", await ReadNamespaceVersionAsync(cs, "prog-deploy"));

            var hostBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            hostBuilder.Services.AddActa(j =>
            {
                j.UseSqlite(cs);
                j.OverrideNamespace<DurableNamesRenamedManifest>("prog-deploy");
                j.AddWorker<DurableNamesRenamedManifest>();
                j.ConfigureOptions(o =>
                {
                    o.DeploymentVersion = "2.0.0";
                    o.ContractDriftMode = ContractDriftMode.Fail;
                    o.Advanced.RunSystemJobs = false;
                });
            });

            using var host = hostBuilder.Build();
            await Assert.ThrowsAsync<ContractDriftException>(() => host.DeployActaAsync(dryRun: true, ct: Ct));
            await Assert.ThrowsAsync<ContractDriftException>(() => host.DeployActaAsync(force: false, dryRun: false, ct: Ct));
            await Assert.ThrowsAsync<ContractDriftException>(() => host.MigrateActaAsync(ct: Ct));
            Assert.Equal("1.0.0", await ReadNamespaceVersionAsync(cs, "prog-deploy"));

            var forced = await host.DeployActaAsync(force: true, dryRun: false, ct: Ct);
            Assert.Equal("2.0.0", Assert.Single(forced.Namespaces).DeploymentVersion);
            Assert.Equal("2.0.0", await ReadNamespaceVersionAsync(cs, "prog-deploy"));

            // Rolling back to an already-seen older version reports IsOlder = true unless force: true is passed.
            var older = await ActaHost.DeployAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DurableNamesFirstManifest>("prog-deploy");
                    j.AddWorker<DurableNamesFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.0.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                ct: Ct
            );
            var olderNs = Assert.Single(older.Namespaces);
            Assert.True(olderNs.IsOlder);
            Assert.Equal("2.0.0", olderNs.CurrentDeploymentVersion);
            Assert.Equal("2.0.0", await ReadNamespaceVersionAsync(cs, "prog-deploy"));

            var forcedMigrate = await ActaHost.MigrateAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DurableNamesFirstManifest>("prog-deploy");
                    j.AddWorker<DurableNamesFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.0.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                force: true,
                ct: Ct
            );
            Assert.False(Assert.Single(forcedMigrate.Namespaces).IsOlder);
            Assert.Equal("1.0.0", await ReadNamespaceVersionAsync(cs, "prog-deploy"));
        }
        finally
        {
            CleanupSqlite(dir, path, cs);
        }
    }

    [Fact]
    public async Task Hub_refuses_MigrateActaAsync_and_DeployActaAsync_with_LedgerRequiredException()
    {
        var services = new ServiceCollection();
        services.AddActa(j => j.AddLedger("us", l => l.UseApi("https://us.internal/acta/api")));
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
        );

        await Assert.ThrowsAsync<LedgerRequiredException>(() => provider.MigrateActaAsync(ct: Ct));
        await Assert.ThrowsAsync<LedgerRequiredException>(() => provider.DeployActaAsync(ct: Ct));
    }

    [Fact]
    public async Task StartupDeploySkipped_logs_at_Warning_level_and_same_version_changes_log_Warning_only_when_committed()
    {
        var (dir, path, cs) = TempSqliteDb();
        try
        {
            await SqliteMigrations.ApplyAsync(cs, ct: Ct);

            await ActaHost.DeployAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DeployFirstManifest>("warn-ns");
                    j.AddWorker<DeployFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.0.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                ct: Ct
            );

            // StartupDeploySkipped must emit at Warning level when another version skips under MigrateOnStartup.
            var startupLog = new CapturingLogger();
            await using (var startupProvider = BuildDeployProvider<DeployFirstManifest>(cs, "warn-ns", "2.0.0", startupLog))
            {
                await startupProvider.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(Ct);
            }
            var skipEntry = Assert.Single(startupLog.Entries);
            Assert.Equal(LogLevel.Warning, skipEntry.Level);
            Assert.Contains("a deploy step has deployed it", skipEntry.Message, StringComparison.Ordinal);

            // Unchanged redeploy at the same version logs no warning.
            var unchangedLog = new CapturingLogger();
            await using (var unchangedProvider = BuildDeployProvider<DeployFirstManifest>(cs, "warn-ns", "1.0.0", unchangedLog))
            {
                await unchangedProvider.DeployActaAsync(ct: Ct);
            }
            Assert.Empty(unchangedLog.Entries);

            // Dry-run with changes at the same version logs no warning because nothing committed.
            var dryRunLog = new CapturingLogger();
            await using (var dryRunProvider = BuildDeployProvider<DeployRetimedManifest>(cs, "warn-ns", "1.0.0", dryRunLog))
            {
                await dryRunProvider.DeployActaAsync(dryRun: true, ct: Ct);
            }
            Assert.Empty(dryRunLog.Entries);

            // Committed schedule change at the same version logs Warning mentioning version and schedule change.
            var scheduleChangeLog = new CapturingLogger();
            await using (var scheduleProvider = BuildDeployProvider<DeployRetimedManifest>(cs, "warn-ns", "1.0.0", scheduleChangeLog))
            {
                await scheduleProvider.DeployActaAsync(ct: Ct);
            }
            var scheduleWarning = Assert.Single(scheduleChangeLog.Entries);
            Assert.Equal(LogLevel.Warning, scheduleWarning.Level);
            Assert.Contains("warn-ns", scheduleWarning.Message, StringComparison.Ordinal);
            Assert.Contains("version 1.0.0", scheduleWarning.Message, StringComparison.Ordinal);
            Assert.Contains("schedules changed", scheduleWarning.Message, StringComparison.Ordinal);

            // Committed definition change without schedule changes at the same version logs Warning mentioning added/changed counts.
            await ActaHost.DeployAsync(
                j =>
                {
                    j.UseSqlite(cs);
                    j.OverrideNamespace<DeployFirstManifest>("warn-def-ns");
                    j.AddWorker<DeployFirstManifest>();
                    j.ConfigureOptions(o =>
                    {
                        o.DeploymentVersion = "1.0.0";
                        o.Advanced.RunSystemJobs = false;
                    });
                },
                ct: Ct
            );
            var defChangeLog = new CapturingLogger();
            await using (var defProvider = BuildDeployProvider<DeploySecondManifest>(cs, "warn-def-ns", "1.0.0", defChangeLog))
            {
                await defProvider.DeployActaAsync(ct: Ct);
            }
            var defWarning = Assert.Single(defChangeLog.Entries);
            Assert.Equal(LogLevel.Warning, defWarning.Level);
            Assert.Contains("warn-def-ns", defWarning.Message, StringComparison.Ordinal);
            Assert.Contains("version 1.0.0", defWarning.Message, StringComparison.Ordinal);
            Assert.Contains("added 1", defWarning.Message, StringComparison.Ordinal);
            Assert.Contains("changed 1", defWarning.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("schedules changed", defWarning.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupSqlite(dir, path, cs);
        }
    }

    private static ServiceProvider BuildDeployProvider<TManifest>(string cs, string ns, string version, CapturingLogger log)
        where TManifest : class, IJobManifest
    {
        var services = new ServiceCollection();
        services.AddActa(j =>
        {
            j.UseSqlite(cs);
            j.OverrideNamespace<TManifest>(ns);
            j.AddWorker<TManifest>();
            j.ConfigureOptions(o =>
            {
                o.DeploymentVersion = version;
                o.Advanced.RunSystemJobs = false;
            });
        });
        services.AddSingleton<ILogger<CatalogDeployer>>(log);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static (string Dir, string Path, string ConnectionString) TempSqliteDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "acta-composable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "app.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
        return (dir, path, cs);
    }

    private static void CleanupSqlite(string dir, string path, string cs)
    {
        SqliteConnection.ClearAllPools();
        SqliteDialect.RemoveWriteQueue(cs);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<int> CountRowsAsync(string cs, string table, string ns)
    {
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT COUNT(*) FROM main.acta_{table} t JOIN main.acta_namespaces n ON n.namespace_id = t.namespace_id WHERE n.namespace_name = @ns;";
        cmd.Parameters.AddWithValue("@ns", ns);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ReadNamespaceVersionAsync(string cs, string ns)
    {
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT deployment_version FROM main.acta_namespaces WHERE namespace_name = @ns;";
        cmd.Parameters.AddWithValue("@ns", ns);
        return await cmd.ExecuteScalarAsync(Ct) as string;
    }

    private sealed class DurableNamesFirstManifest : IJobManifest
    {
        private const string Names =
            """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"guard":"at-most-once","kind":"step","name":"charge-card"}],"unknown":[]}""";

        public static JobDescriptorManifest Descriptors { get; } =
            new(
                "default",
                [TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "add-numbers") with { DurableNames = Names }]
            );
    }

    private sealed class DurableNamesRenamedManifest : IJobManifest
    {
        private const string Names =
            """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"guard":"at-most-once","kind":"step","name":"charge"}],"unknown":[]}""";

        public static JobDescriptorManifest Descriptors { get; } =
            new(
                "default",
                [TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "add-numbers") with { DurableNames = Names }]
            );
    }

    private sealed class DeployFirstManifest : IJobManifest
    {
        private const string ChangedJob = "add-numbers";
        private const string ScheduledJob = "recurring-ping";
        private const string DroppedJob = "failures-audit-probe";

        public static JobDescriptorManifest Descriptors { get; } =
            new("default", [.. TestJobsManifest.Descriptors.Descriptors.Where(d => d.JobName is ChangedJob or ScheduledJob or DroppedJob)]);
    }

    private sealed class DeployRetimedManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } =
            new(
                "default",
                [
                    .. DeployFirstManifest.Descriptors.Descriptors.Select(d =>
                        d.JobName == "recurring-ping"
                            ? d with
                            {
                                Schedules = [.. d.Schedules.Select(s => s with { Expression = "*/10 * * * *" })],
                            }
                            : d
                    ),
                ]
            );
    }

    private sealed class DeploySecondManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } =
            new(
                "default",
                [
                    .. DeployFirstManifest
                        .Descriptors.Descriptors.Where(d => d.JobName != "failures-audit-probe")
                        .Select(d => d.JobName == "add-numbers" ? d with { MaxAttempts = d.MaxAttempts + 1 } : d),
                    TestJobsManifest.Descriptors.Descriptors.First(d =>
                        d.JobName is not ("add-numbers" or "recurring-ping" or "failures-audit-probe")
                    ),
                ]
            );
    }

    private sealed class AlphaManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("alpha", []);
    }

    private sealed class AlphaDuplicateManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("alpha", []);
    }

    private sealed class BetaManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("beta", []);
    }

    private sealed class GammaManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("gamma", []);
    }

    private sealed class FirstBehavior(List<string> log) : IJobPipelineBehavior
    {
        public async ValueTask<JobHandlerOutput> InvokeAsync(object request, JobContext ctx, JobBehaviorDelegate next, CancellationToken ct)
        {
            log.Add("first-pre");
            var output = await next();
            log.Add("first-post");
            return output;
        }
    }

    private sealed class SecondBehavior(List<string> log) : IJobPipelineBehavior
    {
        public async ValueTask<JobHandlerOutput> InvokeAsync(object request, JobContext ctx, JobBehaviorDelegate next, CancellationToken ct)
        {
            log.Add("second-pre");
            var output = await next();
            log.Add("second-post");
            return output;
        }
    }

    private sealed class CapturingLogger : ILogger<CatalogDeployer>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel))
            {
                Entries.Enqueue((logLevel, formatter(state, exception)));
            }
        }
    }
}

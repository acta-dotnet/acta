using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>Builder contract for CLI-host selection.</summary>
public sealed class CliRegistrationTests
{
    [Fact]
    public void Cli_invocation_swaps_the_hosted_service()
    {
        var services = BuildWith(cliArgs: ["status", "1"]);

        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(CliCommandHost));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerRuntimeHost));
        var invocation = (CliInvocation)services.Single(d => d.ServiceType == typeof(CliInvocation)).ImplementationInstance!;
        Assert.Equal(["status", "1"], invocation.Args);
        Assert.Contains("payments", invocation.Namespaces);
    }

    [Fact]
    public void Normal_start_registers_the_worker_host()
    {
        var services = BuildWith(cliArgs: null);

        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(WorkerRuntimeHost));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(CliCommandHost));
    }

    [Fact]
    public async Task Migrate_runs_through_the_host_on_the_configured_database()
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-migrate-{Guid.NewGuid():N}.db");
        try
        {
            var shipped = SchemaMigrations.Discover(typeof(SqliteMigrations).Assembly).Select(m => $"applied {m.Name} to schema acta");

            // The manifest declares no job, so the deploy that follows the schema writes the system jobs alone. It also gives
            // the new database its ledger, unnamed, which the second migrate prints again.
            var (first, firstOutput) = await MigrateAsync(path);
            Assert.Equal(0, first);
            var ledger = Lines(firstOutput)[0];
            Assert.Equal("ledger (no name)", ledger);
            Assert.Equal(
                [
                    ledger,
                    .. shipped,
                    "namespace payments: 1.4.0 (Staging)",
                    "  added    sys.alerts",
                    "  added    sys.retention",
                    "  0 jobs unchanged",
                ],
                Lines(firstOutput)
            );

            var (second, secondOutput) = await MigrateAsync(path);
            Assert.Equal(0, second);
            Assert.Equal(
                [ledger, "schema acta is up to date", "namespace payments: 1.4.0 (Staging)", "  2 jobs unchanged"],
                Lines(secondOutput)
            );
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    // Ctrl-C stops the host, which cancels the token the host handed StartAsync, so a verb sees it as this one does.
    [Fact]
    public async Task A_cancelled_verb_exits_130()
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-cancel-{Guid.NewGuid():N}.db");
        try
        {
            var services = BuildWith(["status", JobRef.New().ToString()], j =>
                j.UseSqlite(o => o.ConnectionString = $"Data Source={path}")
            );
            await using var provider = services.AddLogging().BuildServiceProvider();
            var host = provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single();
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            Assert.Equal(130, await host.RunAsync(new StringWriter(), new StringWriter(), cancelled.Token));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    // A read opens its database read-only: a file nothing created stays uncreated, and an empty one an earlier open left
    // behind reads the same.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_of_an_unprovisioned_database_says_so_in_one_line_and_creates_nothing(bool emptyFileExists)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-unprovisioned-{Guid.NewGuid():N}.db");
        try
        {
            if (emptyFileExists)
            {
                await File.WriteAllBytesAsync(path, [], TestContext.Current.CancellationToken);
            }

            var (exitCode, error, _) = await ReadAsync(path, ["status", JobRef.New().ToString()]);

            Assert.Equal(1, exitCode);
            Assert.Equal(["not provisioned; run `<app> jobs migrate`"], Lines(error));
            Assert.Equal(emptyFileExists, File.Exists(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("status")]
    [InlineData("input")]
    public async Task A_read_of_a_provisioned_database_opens_it_read_only_and_answers(string verb)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-read-{Guid.NewGuid():N}.db");
        try
        {
            Assert.Equal(0, (await MigrateAsync(path)).ExitCode);

            var target = JobRef.New();
            var (exitCode, error, mode) = await ReadAsync(path, [verb, target.ToString()]);

            Assert.Equal(SqliteOpenMode.ReadOnly, mode);
            Assert.Equal(2, exitCode);
            Assert.Equal(["job not found", JobLookup.ByRef(target).NotFoundHint()!], Lines(error));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData]
    [InlineData("--from", "2027-03-26T00:00:00Z")]
    public async Task A_schedule_preview_opens_the_database_read_only_and_answers(params string[] options)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-preview-{Guid.NewGuid():N}.db");
        try
        {
            Assert.Equal(0, (await MigrateAsync(path)).ExitCode);

            var (exitCode, error, mode) = await ReadAsync(path, ["schedule", "preview", "payments/sys.retention/default", .. options]);

            Assert.Equal((0, "", SqliteOpenMode.ReadOnly), (exitCode, error, mode));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task The_sequence_verbs_store_read_and_list_a_sequence()
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-sequence-{id}.db");
        var (name, missing) = ($"invoice.{id}", $"order.{id}");
        try
        {
            Assert.Equal(0, (await MigrateAsync(path)).ExitCode);

            var ensured = await RunAsync(path, ["sequence", "ensure", name, "--at-least", "104283"]);
            Assert.Equal((0, ""), (ensured.ExitCode, ensured.Error));
            Assert.Equal([$"sequence: {name}", "current: 104283"], Lines(ensured.Output));
            Assert.NotEqual(SqliteOpenMode.ReadOnly, ensured.Mode);

            // A lower floor changes nothing, and is no failure.
            Assert.Equal(ensured, await RunAsync(path, ["sequence", "ensure", name, "--at-least", "7"]));

            var got = await RunAsync(path, ["sequence", "get", name]);
            Assert.Equal((0, ensured.Output, "", SqliteOpenMode.ReadOnly), got);

            var listed = await RunAsync(path, ["sequence", "list"]);
            Assert.Equal((0, "", SqliteOpenMode.ReadOnly), (listed.ExitCode, listed.Error, listed.Mode));
            Assert.Equal([$"{name}  104283"], Lines(listed.Output));

            var absent = await RunAsync(path, ["sequence", "get", missing]);
            Assert.Equal((2, ""), (absent.ExitCode, absent.Output));
            Assert.Equal([$"sequence '{missing}' not found."], Lines(absent.Error));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("get", "Not A Name")]
    [InlineData("get", "locks_fence_seq")]
    [InlineData("ensure", "sys.invoice", "--at-least", "1")]
    [InlineData("list", "--prefix", "100%")]
    [InlineData("list", "--after", "no-cursor")]
    public async Task A_sequence_argument_the_api_refuses_exits_64_with_its_reason(params string[] args)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-refused-{Guid.NewGuid():N}.db");
        try
        {
            Assert.Equal(0, (await MigrateAsync(path)).ExitCode);

            var (exitCode, output, error, _) = await RunAsync(path, ["sequence", .. args]);

            Assert.Equal((64, ""), (exitCode, output));
            Assert.Single(Lines(error));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    // A verb the parser refuses and a control with no target are both settled before the ledger loads, so neither opens a
    // database, here one that cannot be opened at all.
    [Theory]
    [InlineData("bogus")]
    [InlineData("cancel")]
    public async Task A_usage_error_exits_64_without_opening_the_database(string verb)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-usage-{Guid.NewGuid():N}", "acta.db");

        var (exitCode, _, _) = await ReadAsync(path, [verb]);

        Assert.Equal(64, exitCode);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    // A read and jobs debug alike load the ledger first and refuse a database the host is not configured for.
    [Theory]
    [InlineData("status")]
    [InlineData("debug")]
    public async Task A_verb_on_a_ledger_the_host_is_not_configured_for_is_refused(string verb)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-cli-ledger-{Guid.NewGuid():N}.db");
        try
        {
            Assert.Equal(0, (await MigrateAsync(path, ledgerName: "eu")).ExitCode);

            var (exitCode, error, _) = await ReadAsync(path, [verb, JobRef.New().ToString()], ledgerName: "zz");

            Assert.Equal(1, exitCode);
            Assert.StartsWith("This host is configured for ledger 'zz', and its database is ledger 'eu'", error, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static IServiceCollection BuildWith(string[]? cliArgs, Action<IActaBuilder>? useProvider = null)
    {
        var services = new ServiceCollection();
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => cliArgs;
        try
        {
            services.AddActa(j =>
            {
                if (useProvider is null)
                {
                    j.Services.AddSingleton(new SelectedProvider(DbProvider.SqlServer));
                }
                else
                {
                    useProvider(j);
                }

                j.OverrideNamespace<FakeManifest>("payments").AddWorker<FakeManifest>().AddCli();
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        return services;
    }

    /// <summary>Runs <c>jobs migrate</c> through the CLI host a SQLite container registers, as the process would.</summary>
    private static async Task<(int ExitCode, string Output)> MigrateAsync(string databasePath, string? ledgerName = null)
    {
        var services = BuildWith(["migrate"], j => UseSqlite(j, databasePath, ledgerName));
        services.Configure<JobsOptions>(o =>
        {
            o.DeploymentVersion = "1.4.0";
            o.EnvironmentName = "Staging";
        });
        await using var provider = services.AddLogging().BuildServiceProvider();
        var host = provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single();
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await host.RunAsync(output, error, TestContext.Current.CancellationToken);
        Assert.True(error.ToString().Length == 0, error.ToString());
        return (exitCode, output.ToString());
    }

    private static async Task<(int ExitCode, string Error, SqliteOpenMode Mode)> ReadAsync(
        string databasePath,
        string[] cliArgs,
        string? ledgerName = null
    )
    {
        var (exitCode, _, error, mode) = await RunAsync(databasePath, cliArgs, ledgerName);
        return (exitCode, error, mode);
    }

    /// <summary>
    /// Runs a verb through the CLI host a SQLite container registers, as the process would, with the open mode its
    /// session's connection string names.
    /// </summary>
    private static async Task<(int ExitCode, string Output, string Error, SqliteOpenMode Mode)> RunAsync(
        string databasePath,
        string[] cliArgs,
        string? ledgerName = null
    )
    {
        var services = BuildWith(cliArgs, j => UseSqlite(j, databasePath, ledgerName));
        await using var provider = services.AddLogging().BuildServiceProvider();
        var host = provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single();
        var (output, error) = (new StringWriter(), new StringWriter());
        var exitCode = await host.RunAsync(output, error, TestContext.Current.CancellationToken);
        var mode = new SqliteConnectionStringBuilder(provider.GetRequiredService<SqlProviderOptions>().ConnectionString).Mode;
        return (exitCode, output.ToString(), error.ToString(), mode);
    }

    private static IActaBuilder UseSqlite(IActaBuilder j, string databasePath, string? ledgerName) =>
        j.UseSqlite(o =>
        {
            o.ConnectionString = $"Data Source={databasePath}";
            o.LedgerName = ledgerName;
        });

    private static string[] Lines(string text) => text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private sealed class FakeManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("default", []);
    }
}

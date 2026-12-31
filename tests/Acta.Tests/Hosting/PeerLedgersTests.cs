using System.Data.Common;
using Acta.Postgres;
using Acta.Sqlite;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// <see cref="IActaBuilder.AddLedger"/> and <see cref="IJobs.For"/> with no database: what a registration and a start
/// refuse, and that a peer's container holds every service its operations need. The conformance peer spec covers the
/// calls, and the list spec the list.
/// </summary>
public sealed class PeerLedgersTests
{
    private const string Home = "Data Source=home.db";

    [Fact]
    public async Task For_answers_a_registered_peer_whose_container_resolves_whole()
    {
        await using var host = Build(a =>
        {
            a.AddLedger("analytics", l => l.UseSqlite("Data Source=analytics.db"));
            a.AddLedger("Archive", l => l.UsePostgres("Host=nowhere;Database=archive", schema: "jobs"));
        });
        var jobs = host.GetRequiredService<IJobs>();

        // Building a peer validates its whole graph and connects to nothing.
        var analytics = jobs.For("analytics");
        var archive = jobs.For("archive");

        Assert.NotSame(jobs, analytics);
        Assert.NotSame(analytics, archive);
        Assert.Same(analytics, jobs.For("analytics"));
        Assert.Equal((DbProvider.Sqlite, DbProvider.Postgres), (analytics.Provider, archive.Provider));
        // A peer reaches the host's other peers too.
        Assert.Same(archive, analytics.For("archive"));
    }

    // A peer's enqueue follows the rule of every enqueue after the first ask: on the step's transaction, or refused.
    [Fact]
    public async Task An_enqueue_on_a_peer_after_the_first_database_ask_carries_the_steps_transaction_or_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Build(a => a.AddLedger("analytics", l => l.UseSqlite("Data Source=analytics.db")));
        var jobs = host.GetRequiredService<JobsOperations>();
        var peer = (JobsOperations)jobs.For("analytics");
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var step = new StepContext(jobId: 1, _ => Task.FromResult<DbTransaction>(connection.BeginTransaction()), jobs: jobs);
        step.Enter();
        var transaction = await step.GetDbTransactionAsync();

        // Carried: the step's own, and a parent it names is a job of the peer's, whatever its number.
        StepContext.Enqueue(peer.Session, transaction, parentJobId: 1, host.GetRequiredService<WorkerWakeupPublisher>());
        var apart = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            peer.EnqueueAsync(new EnqueueJobRequest("reports", "rebuild", JobPayload.None), ct)
        );

        Assert.Contains("on another ledger after the first database ask", apart.Message, StringComparison.Ordinal);
        step.CheckForCommit();
        await step.EndAsync();
    }

    [Fact]
    public async Task For_refuses_a_name_no_AddLedger_registered_and_names_the_ones_it_has()
    {
        await using var host = Build(a => a.AddLedger("analytics", l => l.UseSqlite("Data Source=analytics.db")));
        await using var alone = Build(_ => { });

        var unknown = Assert.Throws<ArgumentException>(() => host.GetRequiredService<IJobs>().For("eu"));
        var none = Assert.Throws<ArgumentException>(() => alone.GetRequiredService<IJobs>().For("analytics"));

        Assert.Equal("ledgerName", unknown.ParamName);
        Assert.Contains("registered: analytics", unknown.Message, StringComparison.Ordinal);
        Assert.Contains("registered: none", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddLedger_refuses_what_cannot_be_a_peer()
    {
        static void Declare(Action<IActaBuilder> declare) => Build(declare).Dispose();

        Assert.Equal(
            "name",
            Assert.Throws<ArgumentException>(() => Declare(a => a.AddLedger("Not A Name", l => l.UseSqlite(Home)))).ParamName
        );
        Assert.Contains(
            "selected no provider",
            Assert.Throws<InvalidOperationException>(() => Declare(a => a.AddLedger("analytics", _ => { }))).Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "already has a provider",
            Assert
                .Throws<InvalidOperationException>(() => Declare(a => a.AddLedger("analytics", l => l.UseSqlite(Home).UseSqlite(Home))))
                .Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "already registered",
            Assert
                .Throws<InvalidOperationException>(() =>
                    Declare(a => a.AddLedger("analytics", l => l.UseSqlite(Home)).AddLedger(" ANALYTICS", l => l.UseSqlite(Home)))
                )
                .Message,
            StringComparison.Ordinal
        );
        Assert.ThrowsAny<ArgumentException>(() => Declare(a => a.AddLedger("analytics", l => l.UseSqlite(" "))));
        Assert.ThrowsAny<ArgumentException>(() => Declare(a => a.AddLedger("analytics", l => l.UseSqlite(Home, schema: "Not A Schema"))));
        Assert.Equal(
            "schema",
            Assert
                .Throws<ArgumentException>(() => Declare(a => a.AddLedger("analytics", l => l.UseSqlite(Home, schema: "sqlite_x"))))
                .ParamName
        );
    }

    [Fact]
    public async Task A_line_keeps_its_APIs_url_and_For_takes_only_a_line_with_a_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Build(a =>
        {
            a.Services.Configure<SqlProviderOptions>(o => o.LedgerName = "eu");
            a.AddLedger("us", l => l.UseApi("https://US.internal/acta/api/"));
            a.AddLedger("ai", l => l.UseApi("http://ai:5000").UseSqlite("Data Source=ai.db"));
        });
        var jobs = host.GetRequiredService<IJobs>();

        // A line's name is answered from the host's configuration, with no read.
        async Task<ListLedgersItem> LineAsync(string name) =>
            Assert.Single((await jobs.Ledger.ListAsync(new ListLedgersQuery(LedgerName: name), ct)).Items);

        Assert.Equal(new ListLedgersItem("us", IsHome: false, "https://us.internal/acta/api"), await LineAsync("us"));
        Assert.Equal(new ListLedgersItem("ai", IsHome: false, "http://ai:5000"), await LineAsync("ai"));
        Assert.NotSame(jobs, jobs.For("ai"));
        var refused = Assert.Throws<InvalidOperationException>(() => jobs.For("us"));
        Assert.Contains("its API's URL only", refused.Message, StringComparison.Ordinal);
        Assert.Contains("AddLedger(\"us\", l => l.UseApi(...).UsePostgres(...))", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("us.internal/acta/api")]
    [InlineData("/acta/api")]
    [InlineData("ftp://us.internal/acta/api")]
    [InlineData("https://ops:secret@us.internal/acta/api")]
    [InlineData("https://@us.internal/acta/api")]
    [InlineData("https://us.internal/acta/api?tenant=1")]
    [InlineData("https://us.internal/acta/api#jobs")]
    public void UseApi_refuses_what_is_not_the_url_of_an_api(string url)
    {
        var thrown = Assert.ThrowsAny<ArgumentException>(() => Build(a => a.AddLedger("us", l => l.UseApi(url))).Dispose());

        Assert.Equal("url", thrown.ParamName);
    }

    [Fact]
    public void UseApi_is_called_once_on_a_line()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            Build(a => a.AddLedger("us", l => l.UseApi("https://us.internal/a").UseApi("https://us.internal/b"))).Dispose()
        );

        Assert.Contains("already has an API URL", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_that_reaches_a_ledger_by_its_API_does_not_start_without_a_name_of_its_own()
    {
        await using var unnamed = Build(a => a.AddLedger("us", l => l.UseApi("https://us.internal/acta/api")));
        await using var peerOnly = Build(a => a.AddLedger("analytics", l => l.UseSqlite("Data Source=analytics.db")));

        var thrown = Assert.Throws<OptionsValidationException>(unnamed.GetRequiredService<SqlProviderOptions>);

        Assert.Contains("AddLedger(\"us\", ...) reaches a ledger by its API", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("SqlProviderOptions.LedgerName", thrown.Message, StringComparison.Ordinal);
        // A line reached by its database asks no name of the host.
        Assert.Null(peerOnly.GetRequiredService<SqlProviderOptions>().LedgerName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_line_that_carries_the_hosts_own_ledger_name_is_refused_at_start(bool byApi)
    {
        await using var host = Build(a =>
        {
            a.Services.Configure<SqlProviderOptions>(o => o.LedgerName = " EU ");
            a.AddLedger("eu", l => _ = byApi ? l.UseApi("https://eu.internal/acta/api") : l.UseSqlite("Data Source=eu.db"));
        });

        var thrown = Assert.Throws<OptionsValidationException>(host.GetRequiredService<SqlProviderOptions>);

        Assert.Contains("AddLedger(\"eu\", ...) carries this host's own ledger name", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_call_through_a_peer_runs_on_the_peers_provider_whatever_the_hosts_own_is()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, peer) = TempFile();
        try
        {
            await SqliteMigrations.ApplyAsync(peer, ct: ct);
            var services = new ServiceCollection();
            services.AddActa(a => a.UsePostgres("Host=nowhere;Database=home").AddLedger("analytics", l => l.UseSqlite(peer)));
            await using var host = services.BuildServiceProvider();

            // The SQLite file is read, by SQLite's own statements, and has a schema and no ledger yet.
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.GetRequiredService<IJobs>().For("analytics").GetAsync(JobRef.New(), ct)
            );

            Assert.Contains("has no ledger", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_host_that_migrates_its_own_ledger_at_startup_leaves_a_peer_as_it_found_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (homePath, home) = TempFile();
        var (peerPath, peer) = TempFile();
        try
        {
            var services = new ServiceCollection();
            services.AddActa(a =>
            {
                a.UseSqlite(o =>
                {
                    o.ConnectionString = home;
                    o.MigrateOnStartup = true;
                });
                a.AddLedger("analytics", l => l.UseSqlite(peer));
                a.OverrideNamespace<TestJobs.TestJobsManifest>("peer-startup");
                a.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            });
            services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            var host = Assert.Single(provider.GetServices<IHostedService>());

            await host.StartAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                provider.GetRequiredService<IJobs>().For("analytics").GetAsync(JobRef.New(), ct)
            );
            await host.StopAsync(ct);

            Assert.True(await CountTablesAsync(home, ct) > 0, "startup did not migrate the host's own ledger.");
            Assert.Equal(0, await CountTablesAsync(peer, ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(homePath);
            File.Delete(peerPath);
        }
    }

    [Fact]
    public async Task A_transient_peer_build_failure_does_not_poison_later_calls()
    {
        await using var host = Build(_ => { });
        var attempts = 0;
        var peer = new LedgerBuilder("analytics");
        peer.UseSqlite("Data Source=analytics.db");
        var realProvider = peer.Provider!;
        peer.Provider = (services, options) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("transient peer build failure");
            }

            realProvider(services, options);
        };

        using var peers = new PeerLedgers(host, new Dictionary<string, LedgerBuilder>(StringComparer.Ordinal) { ["analytics"] = peer });

        Assert.Throws<InvalidOperationException>(() => peers.Jobs("analytics"));
        var built = peers.Jobs("analytics");
        Assert.Equal(2, attempts);
        Assert.Same(built, peers.Jobs("analytics"));
    }

    private static (string Path, string ConnectionString) TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-peer-{Guid.NewGuid():N}.db");
        return (path, new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString);
    }

    private static async Task<long> CountTablesAsync(string connectionString, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'";
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    private static ServiceProvider Build(Action<IActaBuilder> declare)
    {
        var services = new ServiceCollection();
        // No arguments is a host and not a verb, whatever the test runner's own command line is.
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => null;
        try
        {
            services.AddActa(a =>
            {
                a.UseSqlite(Home);
                declare(a);
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        return services.BuildServiceProvider();
    }
}

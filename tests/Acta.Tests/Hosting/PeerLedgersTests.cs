using Acta.Postgres;
using Acta.Sqlite;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Acta.Tests.Hosting;

/// <summary>
/// <see cref="IActaBuilder.AddLedger"/> and <see cref="IJobs.For"/> with no database: what a registration refuses, and
/// that a peer's container holds every service its operations need. The conformance peer spec covers the calls.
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
    public async Task A_call_through_a_peer_runs_on_the_peers_provider_whatever_the_hosts_own_is()
    {
        var ct = TestContext.Current.CancellationToken;
        var (path, peer) = TempFile();
        try
        {
            await SqliteMigrations.ApplyAsync(peer, cancellationToken: ct);
            var services = new ServiceCollection();
            services.UseActa(a => a.UsePostgres("Host=nowhere;Database=home").AddLedger("analytics", l => l.UseSqlite(peer)));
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
            services.UseActa(a =>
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
            services.Configure<JobsOptions>(o => o.RunSystemJobs = false);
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
            services.UseActa(a =>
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

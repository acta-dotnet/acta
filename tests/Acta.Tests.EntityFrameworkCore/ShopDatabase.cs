using System.Data.Common;
using Acta.EntityFrameworkCore;
using Acta.Postgres;
using Acta.Sqlite;
using Acta.SqlServer;
using Acta.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// A database with Acta's schema, the shop's tables and two outbox tables, and one test host deployed in the run's
/// namespace, whose relay drains <see cref="RelayTable"/>. The host's own container registers the shop context for the
/// handlers that take one; a spec registers the contexts it saves through in a container of its own.
/// </summary>
public sealed class ShopDatabase : IAsyncDisposable
{
    /// <summary>The outbox table the host's relay drains; every other outbox spec stages into <c>acta_outbox</c>, which nothing drains.</summary>
    public const string RelayTable = "shop_relay";

    private ShopDatabase(DbProvider provider, string connectionString, string jobNamespace, IActaTestHost host)
    {
        Provider = provider;
        ConnectionString = connectionString;
        Namespace = jobNamespace;
        Host = host;
    }

    public DbProvider Provider { get; }

    public string ConnectionString { get; }

    public string Namespace { get; }

    public IActaTestHost Host { get; }

    public static async Task<ShopDatabase> StartAsync(DbProvider provider, string connectionString, string jobNamespace)
    {
        // A migrating start creates the database when it is missing and installs the schema, then deploys the namespace.
        var host = await ActaTestHost.StartAsync(
            (j, _) =>
                UseActa(j, provider, connectionString)
                    .AddPayloadSerializer<PackedSerializer>()
                    .OverrideNamespace<EntityFrameworkCoreJobs>(jobNamespace)
                    .AddWorker<EntityFrameworkCoreJobs>(w =>
                        w.AddOutboxRelay("shop", source => UseSource(source, provider, connectionString).Table = RelayTable)
                    ),
            new ActaTestHostOptions
            {
                ConfigureServices = services =>
                {
                    services.AddDbContextFactory<ShopDb>(o => UseShop(o, provider, connectionString, retry: false).UseActa());
                    services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<ShopDb>>().CreateDbContext());
                    // The contexts a step asks for by type, one for each way a step can meet a registration.
                    services.AddDbContext<AuditDb>(o => UseShop(o, provider, connectionString, retry: false).UseActa());
                    services.AddDbContext<ReentrantDb>(o =>
                        UseShop(o, provider, connectionString, retry: false).AddInterceptors(new ReenterOnJoin()).UseActa()
                    );
                    if (provider == DbProvider.Postgres)
                    {
                        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connectionString).MapEnum<ShopState>("shop_state").Build());
                        services.AddDbContext<MappedDb>(
                            (sp, o) =>
                                o.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), n => n.MapEnum<ShopState>("shop_state")).UseActa()
                        );
                    }
                    services.AddDbContextPool<PooledDb>(o => UseShop(o, provider, connectionString, retry: false).UseActa());
                    services.AddDbContext<RetryingDb>(o => UseShop(o, provider, connectionString, retry: true).UseActa());
                    services.AddDbContext<PlainDb>(o => UseShop(o, provider, connectionString, retry: false));
                    services.AddDbContext<ElsewhereDb>(o =>
                        UseShop(o, provider, Elsewhere(provider, connectionString), retry: false).UseActa()
                    );
                },
            }
        );
        var database = new ShopDatabase(provider, connectionString, jobNamespace, host);
        await database.CreateTablesAsync();
        await database.WarmUpAsync();
        return database;
    }

    public static DbContextOptionsBuilder UseShop(DbContextOptionsBuilder o, DbProvider provider, string connectionString, bool retry) =>
        provider switch
        {
            DbProvider.Postgres => o.UseNpgsql(connectionString, n =>
            {
                if (retry)
                {
                    n.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), ["40001"]);
                }
            }),
            DbProvider.SqlServer => o.UseSqlServer(connectionString, s =>
            {
                if (retry)
                {
                    s.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), [51000]);
                }
            }),
            _ => o.UseSqlite(connectionString, s =>
            {
                if (retry)
                {
                    s.ExecutionStrategy(d => new SqliteRetryingStrategy(d));
                }
            }),
        };

    /// <summary>The connection string with another database's name in it. Nothing opens it, so no such database exists.</summary>
    private static string Elsewhere(DbProvider provider, string connectionString) =>
        provider switch
        {
            DbProvider.Postgres => new NpgsqlConnectionStringBuilder(connectionString)
            {
                Database = "acta-test-ef-elsewhere",
            }.ConnectionString,
            DbProvider.SqlServer => new SqlConnectionStringBuilder(connectionString)
            {
                InitialCatalog = "acta-test-ef-elsewhere",
            }.ConnectionString,
            _ => new SqliteConnectionStringBuilder(connectionString)
            {
                DataSource = new SqliteConnectionStringBuilder(connectionString).DataSource + ".elsewhere",
            }.ConnectionString,
        };

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        if (Provider == DbProvider.Sqlite)
        {
            SqliteConnection.ClearAllPools();
            var path = new SqliteConnectionStringBuilder(ConnectionString).DataSource;
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    private static IActaBuilder UseActa(IActaBuilder j, DbProvider provider, string connectionString)
    {
        void Configure(SqlProviderOptions o)
        {
            o.ConnectionString = connectionString;
            o.MigrateOnStartup = true;
        }
        return provider switch
        {
            DbProvider.Postgres => j.UsePostgres(Configure),
            DbProvider.SqlServer => j.UseSqlServer(Configure),
            _ => j.UseSqlite(Configure),
        };
    }

    private static IOutboxSourceBuilder UseSource(IOutboxSourceBuilder source, DbProvider provider, string connectionString) =>
        provider switch
        {
            DbProvider.Postgres => source.UsePostgres(connectionString),
            DbProvider.SqlServer => source.UseSqlServer(connectionString),
            _ => source.UseSqlite(connectionString),
        };

    private async Task CreateTablesAsync()
    {
        await using DbConnection connection = Provider switch
        {
            DbProvider.Postgres => new NpgsqlConnection(ConnectionString),
            DbProvider.SqlServer => new SqlConnection(ConnectionString),
            _ => new SqliteConnection(ConnectionString),
        };
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = Provider switch
        {
            DbProvider.Postgres => """
                DO $$ BEGIN
                    CREATE TYPE shop_state AS ENUM ('paid');
                EXCEPTION WHEN duplicate_object THEN NULL;
                END $$;
                CREATE TABLE IF NOT EXISTS shop_orders ("Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, "Number" varchar(64) NOT NULL UNIQUE);
                CREATE TABLE IF NOT EXISTS shop_notes ("Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, "Text" varchar(64) NOT NULL);
                """,
            DbProvider.SqlServer => """
                IF OBJECT_ID(N'dbo.shop_orders', N'U') IS NULL
                    CREATE TABLE dbo.shop_orders (Id int IDENTITY PRIMARY KEY, Number nvarchar(64) NOT NULL UNIQUE);
                IF OBJECT_ID(N'dbo.shop_notes', N'U') IS NULL
                    CREATE TABLE dbo.shop_notes (Id int IDENTITY PRIMARY KEY, Text nvarchar(64) NOT NULL);
                """,
            _ => """
                CREATE TABLE IF NOT EXISTS shop_orders (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, Number TEXT NOT NULL UNIQUE);
                CREATE TABLE IF NOT EXISTS shop_notes (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, Text TEXT NOT NULL);
                """,
        };
        await command.ExecuteNonQueryAsync();
        foreach (var table in new[] { "acta_outbox", RelayTable })
        {
            _ = Provider switch
            {
                DbProvider.Postgres => await PostgresMigrations.ApplyOutboxAsync(ConnectionString, table),
                DbProvider.SqlServer => await SqlServerMigrations.ApplyOutboxAsync(ConnectionString, table),
                _ => await SqliteMigrations.ApplyOutboxAsync(ConnectionString, table),
            };
        }
    }

    /// <summary>
    /// Builds EF Core's model for each configuration the specs save through, opens the connection pools, and runs a staged
    /// save, a save in the application's transaction, a handler with steps, and a step on each context type that
    /// saves in one, once, so no spec pays for a first use.
    /// </summary>
    private async Task WarmUpAsync()
    {
        var key = "warm-up-" + Namespace;
        foreach (var retry in new[] { false, true })
        {
            var services = new ServiceCollection();
            services.AddSingleton(Host.Jobs);
            services.AddSingleton(Host.Services.GetRequiredService<IWorkerWakeup>());
            services.AddDbContext<ShopDb>(o => UseShop(o, Provider, ConnectionString, retry).UseActa());
            await using var container = services.BuildServiceProvider();
            await using var scope = container.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            var order = new Order { Number = $"{key}-{retry}" };
            db.Orders.Add(order);
            db.Enqueue(order, o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)), o => o.CorrelationKey(key));
            await db.SaveChangesAsync();
            await db
                .Database.CreateExecutionStrategy()
                .ExecuteAsync(async () =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    db.Notes.Add(new Note { Text = key });
                    db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
                    await db.SaveChangesAsync();
                    await CountAsync(key);
                    await transaction.CommitAsync();
                });
        }
        var jobs = await CountAsync(key);
        await Host.Jobs.GetInputAsync<SendInvoice>(jobs.Items[0].JobRef);
        var charge = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.ChargeScoped(new ChargeOrder(key)));
        await Host.RunOnceAsync(charge.JobRef);
        foreach (var mode in new[] { StepOrders.Save, StepOrders.TwoContexts, StepOrders.Pooled, StepOrders.Retrying })
        {
            var step = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.StepOrder(new StepOrder($"{key}-{mode}", mode)));
            await Host.RunOnceAsync(step.JobRef);
        }
    }

    /// <summary>The reads a spec counts with: a context without Acta, which EF Core builds a model for apart, and the ledger.</summary>
    private async Task<ListJobsResponse> CountAsync(string key)
    {
        var plain = new DbContextOptionsBuilder<ShopDb>();
        UseShop(plain, Provider, ConnectionString, retry: false);
        await using (var db = new ShopDb(plain.Options))
        {
            await db.Orders.CountAsync(o => o.Number.StartsWith(key));
            await db.Notes.CountAsync(n => n.Text.StartsWith(key));
        }
        return await Host.Jobs.ListAsync(new ListJobsQuery(JobNamespace: Namespace, CorrelationKey: key));
    }
}

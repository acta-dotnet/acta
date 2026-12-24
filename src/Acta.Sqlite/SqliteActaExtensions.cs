using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Sqlite;

/// <summary>Selects SQLite as Acta's durable provider or as an external-outbox relay source.</summary>
public static class SqliteActaExtensions
{
    /// <summary>
    /// Selects SQLite as Acta's durable provider. SQLite has no stored routines, so every command runs as inline SQL
    /// and bulk shapes are bound as JSON. SQLite has no schemas either, so the schema is the prefix of every table, index
    /// and view Acta creates in the connection's own database: <c>acta_jobs</c> by default, <c>billing_jobs</c> for a
    /// schema of <c>billing</c>. A schema that begins with <c>sqlite</c> fails at startup, since SQLite reserves the prefix.
    /// </summary>
    public static IActaBuilder UseSqlite(this IActaBuilder builder, Action<SqlProviderOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return ActaProviderRegistration.Use<SqliteDialect, SqliteSchemaMigrator>(builder, DbProvider.Sqlite, o =>
        {
            configure(o);
            if (o.Schema.StartsWith("sqlite", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"SqlProviderOptions.Schema must not begin with 'sqlite' on SQLite: the schema is the prefix of every Acta "
                        + $"table name ('{o.Schema}_jobs'), and SQLite reserves names beginning 'sqlite_' for its own tables."
                );
            }
        });
    }

    /// <summary>
    /// Selects SQLite as Acta's durable provider at <paramref name="connectionString"/>, then runs
    /// <paramref name="configure"/> for the other options; a connection string it sets wins.
    /// </summary>
    public static IActaBuilder UseSqlite(
        this IActaBuilder builder,
        string connectionString,
        Action<SqlProviderOptions>? configure = null
    ) =>
        builder.UseSqlite(o =>
        {
            o.ConnectionString = connectionString;
            configure?.Invoke(o);
        });

    /// <summary>
    /// Selects a file-backed SQLite database at <paramref name="filePath"/> with schema migrations applied at startup,
    /// then runs <paramref name="configure"/> for any further options. The start creates the file when it is missing,
    /// though not its folder, puts it in WAL mode, and applies the migrations it lacks in one transaction, so a start
    /// that is killed part-way leaves a file the next start completes.
    /// </summary>
    public static IActaBuilder UseSqliteFile(this IActaBuilder builder, string filePath, Action<SqlProviderOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString;
        return builder.UseSqlite(o =>
        {
            o.ConnectionString = connectionString;
            o.MigrateOnStartup = true;
            configure?.Invoke(o);
        });
    }

    extension(ActaHost)
    {
        /// <summary>
        /// Opens a standalone hostless Acta runtime backed by the SQLite file at <paramref name="filePath"/> with
        /// schema migrations applied at startup.
        /// </summary>
        public static Task<ActaHost> OpenSqliteAsync(
            string filePath,
            Action<IActaBuilder>? configure = null,
            Action<IServiceCollection>? configureServices = null,
            CancellationToken ct = default
        ) =>
            ActaHost.StartAsync(
                j =>
                {
                    j.UseSqliteFile(filePath);
                    configure?.Invoke(j);
                },
                configureServices,
                ct
            );

        /// <summary>
        /// Opens a standalone hostless Acta runtime backed by an ephemeral in-memory SQLite database.
        /// </summary>
        public static Task<ActaHost> OpenSqliteEphemeralAsync(
            Action<IActaBuilder>? configure = null,
            Action<IServiceCollection>? configureServices = null,
            CancellationToken ct = default
        ) =>
            ActaHost.StartAsync(
                j =>
                {
                    j.UseSqliteEphemeral();
                    configure?.Invoke(j);
                },
                configureServices,
                ct
            );
    }

    /// <summary>
    /// Selects SQLite held in this process's memory as Acta's provider, for a program that accepts losing every job:
    /// no connection string, the schema and the jobs applied at start, and a database per host that is gone when the
    /// host is disposed or the process ends. Reads and writes take turns, SQLite caps the database at 1 GiB, and the
    /// <c>jobs</c> CLI verbs, which run in a process of their own, do not reach it.
    /// </summary>
    public static IActaBuilder UseSqliteEphemeral(this IActaBuilder builder)
    {
        var services = builder.UseSqlite(static o => o.MigrateOnStartup = true).Services;
        services.AddSingleton<SqliteEphemeralDatabase>();
        services
            .AddOptions<SqlProviderOptions>()
            .Configure<SqliteEphemeralDatabase>(static (o, database) => o.ConnectionString = database.ConnectionString);
        return builder;
    }

    /// <summary>
    /// Reaches a peer ledger in the SQLite database at <paramref name="connectionString"/>, in <paramref name="schema"/>,
    /// <c>acta</c> when omitted. Its command timeout and deadlock retries are the host's own.
    /// </summary>
    public static ILedgerBuilder UseSqlite(this ILedgerBuilder ledger, string connectionString, string? schema = null)
    {
        if (schema?.StartsWith("sqlite", StringComparison.Ordinal) == true)
        {
            throw new ArgumentException(
                $"A SQLite schema must not begin with 'sqlite': it is the prefix of every Acta table name ('{schema}_jobs'), and SQLite reserves names beginning 'sqlite_'.",
                nameof(schema)
            );
        }

        return ActaProviderRegistration.UsePeer<SqliteDialect, SqliteSchemaMigrator>(ledger, DbProvider.Sqlite, connectionString, schema);
    }

    /// <summary>
    /// Selects the producer's SQLite database at <paramref name="connectionString"/> as the external-outbox relay
    /// source. The source is independent of the ledger's provider and may be another database or provider; schema and
    /// table overrides live on the source builder. Nothing connects at startup.
    /// </summary>
    public static IOutboxSourceBuilder UseSqlite(this IOutboxSourceBuilder source, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ((OutboxSourceBuilder)source).SetStoreFactory(new OutboxSourceFactory(connectionString, new SqliteOutboxDialect(), "main"));
        return source;
    }
}

/// <summary>
/// One in-memory database and the connection that keeps it: SQLite frees it when its last connection closes, and the
/// driver's pool alone would lose it to any pool clear in the process.
/// </summary>
internal sealed class SqliteEphemeralDatabase : IDisposable
{
    private readonly SqliteConnection _held;

    public SqliteEphemeralDatabase()
    {
        ConnectionString = new SqliteConnectionStringBuilder { DataSource = $"/acta-{Guid.NewGuid():N}", Vfs = "memdb" }.ConnectionString;
        _held = new SqliteConnection(ConnectionString);
        _held.Open();
    }

    public string ConnectionString { get; }

    public void Dispose()
    {
        _held.Dispose();
        // The pool keeps closed connections open. A new connection names the pool in use now, which a pool clear and an
        // idle spell can have moved off the held connection's.
        using var current = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(current);
        SqliteDialect.RemoveWriteQueue(ConnectionString);
    }
}

namespace Acta;

/// <summary>Connection and schema options shared by every SQL provider package.</summary>
public sealed class SqlProviderOptions
{
    /// <summary>
    /// Provider connection string, naming the database that holds the Acta schema.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Schema name in which Acta tables, indexes, views, and sequences live. Default <c>acta</c>;
    /// override pre-install for co-deployment-per-DB scenarios. SQLite has no schemas, so there it is the prefix of
    /// every name Acta creates in the database file (<c>acta_jobs</c>).
    /// </summary>
    public string Schema { get; set; } = "acta";

    /// <summary>
    /// When <c>true</c>, startup creates the database if it is missing and applies the migrations it lacks before any
    /// catalog write, then writes the app's jobs and schedules. Whether to set it depends on whether the application may
    /// run DDL and on how its organisation applies migrations: where a deploy step or a DBA does, leave it <c>false</c>,
    /// the default, and run <c>&lt;app&gt; jobs migrate</c> or the published script. A start under it records no
    /// version, so every start writes its own build's definitions, in a namespace no deploy verb has deployed.
    /// </summary>
    public bool MigrateOnStartup { get; set; }

    /// <summary>
    /// The name of the ledger this host's database is, <c>[a-z](?:[a-z0-9-]{0,14}[a-z0-9])?</c> (1 to 16 lowercase letters,
    /// digits, and hyphens, a letter first and no hyphen last, as <c>eu-west-1</c>), trimmed and lowercased. Left out, nothing
    /// is named and nothing is checked. Set, a deploy names an unnamed ledger with it, and a deploy, a host start, or a CLI
    /// verb is refused when the database is a ledger of another name. An empty or whitespace name is refused,
    /// not read as unset.
    /// </summary>
    public string? LedgerName { get; set; }

    /// <summary>
    /// Optional display text recorded on the <c>ledgers</c> row, trimmed. Max 128 characters, and non-whitespace when
    /// supplied. Every deploy rewrites a value set here; left unset, the value an operator set by hand stays.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Optional notes recorded on the <c>ledgers</c> row, trimmed. Max 512 characters, and non-whitespace when supplied.
    /// Every deploy rewrites a value set here; left unset, the value an operator set by hand stays.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>Advanced command-timeout and deadlock-retry settings.</summary>
    public SqlProviderAdvancedOptions Advanced { get; } = new();
}

/// <summary>Advanced command-timeout and deadlock-retry settings on <see cref="SqlProviderOptions"/>.</summary>
public sealed class SqlProviderAdvancedOptions
{
    /// <summary>Safety ceiling for deadlock retry attempts.</summary>
    internal const int MaxDeadlockRetryAttempts = 100;

    /// <summary>
    /// Maximum execution time for every runtime operation command, applied by the store to all
    /// operations uniformly. Rounded up to whole seconds. Default 30 seconds. Must be positive;
    /// startup validation rejects zero (ADO.NET's infinite-timeout sentinel), which conflicts with
    /// the lease model.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum attempts for a store operation the database aborted as a deadlock victim or with a serialization failure,
    /// and on SQL Server for a state reset that finds a signal or a child latch first stored after
    /// it began, counting the first try. The rolled-back operation re-runs on a fresh connection with a small randomized
    /// backoff between attempts. On PostgreSQL and SQL Server it also bounds the schema apply this host runs at startup
    /// or for <c>jobs migrate</c>. Default 5; set to 1 to disable retry. Startup validation rejects a value outside 1..100.
    /// </summary>
    public int DeadlockRetryAttempts { get; set; } = 5;
}

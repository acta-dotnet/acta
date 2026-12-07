namespace Acta.Postgres;

/// <summary>Selects PostgreSQL as Acta's durable provider or as an external-outbox relay source.</summary>
public static class PostgresActaExtensions
{
    /// <summary>Selects PostgreSQL as Acta's durable provider, configured by its connection string and schema options.</summary>
    public static IActaBuilder UsePostgres(this IActaBuilder builder, Action<SqlProviderOptions> configure) =>
        ActaProviderRegistration.Use<PostgresDialect, PostgresSchemaMigrator>(builder, DbProvider.Postgres, configure);

    /// <summary>
    /// Selects PostgreSQL as Acta's durable provider at <paramref name="connectionString"/>, then runs
    /// <paramref name="configure"/> for the other options; a connection string it sets wins.
    /// </summary>
    public static IActaBuilder UsePostgres(
        this IActaBuilder builder,
        string connectionString,
        Action<SqlProviderOptions>? configure = null
    ) =>
        builder.UsePostgres(o =>
        {
            o.ConnectionString = connectionString;
            configure?.Invoke(o);
        });

    /// <summary>
    /// Reaches a peer ledger in the PostgreSQL database at <paramref name="connectionString"/>, in <paramref name="schema"/>,
    /// <c>acta</c> when omitted. Its command timeout and deadlock retries are the host's own.
    /// </summary>
    public static ILedgerBuilder UsePostgres(this ILedgerBuilder ledger, string connectionString, string? schema = null) =>
        ActaProviderRegistration.UsePeer<PostgresDialect, PostgresSchemaMigrator>(ledger, DbProvider.Postgres, connectionString, schema);

    /// <summary>
    /// Selects the producer's PostgreSQL database at <paramref name="connectionString"/> as the external-outbox relay
    /// source. The source is independent of the ledger's provider and may be another database or provider; schema and
    /// table overrides live on the source builder. Nothing connects at startup.
    /// </summary>
    public static IOutboxSourceBuilder UsePostgres(this IOutboxSourceBuilder source, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ((OutboxSourceBuilder)source).SetStoreFactory(
            new OutboxSourceFactory(connectionString, new OutboxSourceDialect(PostgresDialect.SharedOutboxInner), "public")
        );
        return source;
    }
}

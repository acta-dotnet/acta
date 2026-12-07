using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Storage;

/// <summary>
/// CockroachDB ignores <c>FOR SHARE</c> row locks under SERIALIZABLE, which silently breaks Acta's execution fences,
/// and refuses laned enqueues. Owned connections and startup preflight refuse a CockroachDB session whose default
/// isolation is not READ COMMITTED.
/// </summary>
public sealed class PgCockroachIsolationPreflightSpec : IntegrationSpec<PgConformanceFixture>
{
    [Fact(DisplayName = "CockroachDB startup preflight and owned session open fail fast when default isolation is SERIALIZABLE")]
    public async Task Cockroach_fails_fast_under_serializable_and_accepts_read_committed()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.CockroachDb,
            "CockroachDB isolation enforcement applies only to CockroachDB."
        );
        var ct = TestContext.Current.CancellationToken;

        var serializable = new NpgsqlConnectionStringBuilder(Schema.ConnectionString)
        {
            Options = "-c default_transaction_isolation=serializable",
            Pooling = false,
        }.ConnectionString;

        var preflightError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresSchemaMigrator.PreflightAsync(serializable, Schema.SchemaName, ct)
        );
        Assert.Contains("transaction_isolation", preflightError.Message, StringComparison.Ordinal);
        Assert.Contains("read committed", preflightError.Message, StringComparison.OrdinalIgnoreCase);

        var applyError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresMigrations.ApplyAsync(serializable, Schema.SchemaName, ct)
        );
        Assert.Contains("transaction_isolation", applyError.Message, StringComparison.Ordinal);

        var startupError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresSchemaMigrator.EnsureDatabaseAndApplyAsync(serializable, Schema.SchemaName, retryAttempts: 1, ct)
        );
        Assert.Contains("transaction_isolation", startupError.Message, StringComparison.Ordinal);

        using var dialect = new PostgresDialect();
        var badSession = new DbSession(
            new SqlProviderOptions { ConnectionString = serializable, Schema = Schema.SchemaName },
            dialect,
            ProviderSqlResources.Catalog(dialect.DialectToken, Schema.SchemaName)
        );
        var openError = await Assert.ThrowsAsync<InvalidOperationException>(() => badSession.OpenConnectionAsync(ct));
        Assert.Contains("transaction_isolation", openError.Message, StringComparison.Ordinal);

        // An external outbox source on CockroachDB may stay SERIALIZABLE because its inline writes open READ COMMITTED blocks.
        var outboxDialect = new OutboxSourceDialect(dialect);
        var outboxSession = new DbSession(
            new SqlProviderOptions { ConnectionString = serializable, Schema = Schema.SchemaName },
            outboxDialect,
            ProviderSqlResources.Catalog(outboxDialect.DialectToken, Schema.SchemaName)
        );
        await using (await outboxSession.OpenConnectionAsync(ct)) { }

        // READ COMMITTED passes preflight and opens cleanly.
        await PostgresSchemaMigrator.PreflightAsync(Schema.ConnectionString, Schema.SchemaName, ct);
        var goodSession = new DbSession(
            new SqlProviderOptions { ConnectionString = Schema.ConnectionString, Schema = Schema.SchemaName },
            dialect,
            ProviderSqlResources.Catalog(dialect.DialectToken, Schema.SchemaName)
        );
        await using (await goodSession.OpenConnectionAsync(ct)) { }
        await using (await goodSession.OpenConnectionAsync(ct)) { }
    }
}

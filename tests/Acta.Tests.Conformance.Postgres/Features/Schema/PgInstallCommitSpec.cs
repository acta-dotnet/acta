using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schema;

/// <summary>
/// An install commits under the provisioning timeout, as the statements before its commit run, whatever Command Timeout
/// the connection string sets. A deferred constraint trigger on the probe's history table holds the commit open past it.
/// </summary>
[Collection(SchemaDdlAlone.Name)]
public sealed class PgInstallCommitSpec : IntegrationSpec<PgConformanceFixture>
{
    [Fact(DisplayName = "An install whose commit outlasts the connection's command timeout still commits")]
    public async Task A_commit_outlasting_the_command_timeout_lands()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "CockroachDB and YugabyteDB have no deferred constraint trigger to hold a commit open."
        );
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: []);
        var schema = probe.SchemaName;
        await using var conn = new NpgsqlConnection(probe.ConnectionString);
        await conn.OpenAsync(ct);
        await TestDdl.RunAsync(() =>
            PgConformanceFixture.ExecuteDdlAsync(
                conn,
                $"""
                CREATE FUNCTION {schema}.hold_the_commit() RETURNS TRIGGER LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM pg_sleep(2);
                    RETURN NULL;
                END
                $$;
                CREATE CONSTRAINT TRIGGER hold_the_commit AFTER INSERT ON {schema}.migrations
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {schema}.hold_the_commit();
                """
            )
        );
        var oneSecond = new NpgsqlConnectionStringBuilder(probe.ConnectionString) { CommandTimeout = 1 }.ConnectionString;

        var applied = await TestDdl.RunAsync(() => PostgresMigrations.ApplyAsync(oneSecond, schema, ct));

        var shipped = SchemaMigrations.Discover(typeof(PostgresMigrations).Assembly).Select(m => m.Name).ToList();
        Assert.Equal(shipped, applied);
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {schema}.migrations", conn);
        Assert.Equal(shipped.Count, (long)(await count.ExecuteScalarAsync(ct))!);
    }
}

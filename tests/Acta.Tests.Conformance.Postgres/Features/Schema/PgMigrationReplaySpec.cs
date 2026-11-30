using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schema;

/// <summary>
/// A schema apply the server aborts with a serialization failure (40001) runs again from its start and records each
/// migration once. PostgreSQL never answers the install 40001, which begins at READ COMMITTED there, so a trigger on the
/// probe's history table raises it at the apply's first history row.
/// </summary>
[Collection(SchemaDdlAlone.Name)]
public sealed class PgMigrationReplaySpec : IntegrationSpec<PgConformanceFixture>
{
    [Fact(DisplayName = "An apply aborted with 40001 runs again from its start and records each migration once")]
    public async Task An_apply_aborted_with_40001_runs_again_from_its_start()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer == PgServer.YugabyteDb,
            "YugabyteDB hands each session its own block of a sequence's values, so a sequence cannot count the attempts."
        );
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: []);
        var schema = probe.SchemaName;
        await using var conn = new NpgsqlConnection(probe.ConnectionString);
        await conn.OpenAsync(ct);
        // A sequence counts the history writes of every attempt, since no rollback takes a value back.
        await TestDdl.RunAsync(() =>
            PgConformanceFixture.ExecuteDdlAsync(
                conn,
                $"""
                CREATE SEQUENCE {schema}.history_writes;
                CREATE FUNCTION {schema}.abort_first_history_write() RETURNS TRIGGER LANGUAGE plpgsql AS $$
                BEGIN
                    IF nextval('{schema}.history_writes') = 1 THEN
                        RAISE EXCEPTION 'the first history write is aborted' USING ERRCODE = 'serialization_failure';
                    END IF;
                    RETURN NEW;
                END
                $$;
                CREATE TRIGGER abort_first_history_write BEFORE INSERT ON {schema}.migrations
                    FOR EACH ROW EXECUTE FUNCTION {schema}.abort_first_history_write();
                """
            )
        );

        var applied = await TestDdl.RunAsync(() => PostgresMigrations.ApplyAsync(probe.ConnectionString, schema, ct));

        var shipped = SchemaMigrations.Discover(typeof(PostgresMigrations).Assembly).Select(m => m.Name).ToList();
        Assert.Equal(shipped, applied);
        await using var read = new NpgsqlCommand(
            $"SELECT (SELECT count(*) FROM {schema}.migrations), (SELECT last_value FROM {schema}.history_writes)",
            conn
        );
        await using var reader = await read.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(shipped.Count, reader.GetInt64(0));
        Assert.Equal(shipped.Count + 1, reader.GetInt64(1));
    }
}

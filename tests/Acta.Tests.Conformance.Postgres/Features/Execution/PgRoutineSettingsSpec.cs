using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Execution;

/// <summary>
/// The plan settings of claim_jobs and complete_executions (docs/sql-internals.md, "Locking reads seek"). Every call
/// answers the same without them, only slower, so nothing else here would notice them gone.
/// </summary>
public sealed class PgRoutineSettingsSpec : IntegrationSpec<ConformanceFixture>
{
    [Fact(DisplayName = "On native PostgreSQL the claim and the completion keep one generic plan and never scan")]
    public async Task Claim_and_completion_carry_their_plan_settings()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "CockroachDB has no function settings, and YugabyteDB keeps its planner's defaults."
        );
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(Schema.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT p.proname || ': ' || array_to_string(ARRAY(SELECT e FROM unnest(p.proconfig) AS e ORDER BY e), ', ')
            FROM pg_catalog.pg_proc p
            INNER JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = '{Schema.SchemaName}' AND p.proname IN ('claim_jobs', 'complete_executions')
            ORDER BY p.proname
            """;
        var settings = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                settings.Add(reader.GetString(0));
            }
        }

        Assert.Equal(
            [
                "claim_jobs: enable_seqscan=off, plan_cache_mode=force_generic_plan",
                "complete_executions: enable_seqscan=off, plan_cache_mode=force_generic_plan",
            ],
            settings
        );
    }
}

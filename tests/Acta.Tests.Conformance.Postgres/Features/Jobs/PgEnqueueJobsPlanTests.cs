using System.Text.Json;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// The plan enqueue_jobs stages a laned batch with under a generic plan, captured by auto_explain from inside the
/// routine: the batch rows meet the lanes the call locked in one pass. A small analyzed catalog is where that join
/// turns into a rescan of the lane array once per row, so the class has a schema of its own.
/// </summary>
[Deploys("add-numbers")]
public sealed class PgEnqueueJobsPlanTests : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgEnqueueJobsPlanTests>>
{
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "enqueue_jobs meets a laned batch's locked lanes in one pass under a generic plan")]
    public async Task A_laned_batch_meets_its_locked_lanes_in_one_pass()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "Capturing the plans needs PostgreSQL's auto_explain module."
        );
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new NpgsqlConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        var schema = Schema.SchemaName;
        await ExecuteAsync(conn, $"ANALYZE {schema}.namespaces; ANALYZE {schema}.definitions; ANALYZE {schema}.tenants", ct);
        var plans = new List<JsonElement>();
        conn.Notice += (_, e) =>
        {
            var json = e.Notice.MessageText.IndexOf('{', StringComparison.Ordinal);
            if (json >= 0)
            {
                plans.Add(JsonDocument.Parse(e.Notice.MessageText[json..]).RootElement.Clone());
            }
        };
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await ExecuteAsync(conn, "LOAD 'auto_explain'", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            Assert.Skip("Loading auto_explain needs a superuser connection.");
        }
        await ExecuteAsync(
            conn,
            "SET LOCAL plan_cache_mode = force_generic_plan; SET LOCAL auto_explain.log_min_duration = 0; "
                + "SET LOCAL auto_explain.log_analyze = on; SET LOCAL auto_explain.log_nested_statements = on; "
                + "SET LOCAL auto_explain.log_format = 'json'; SET LOCAL auto_explain.log_level = 'notice'; "
                + "SET LOCAL client_min_messages = 'notice'",
            ct
        );

        var payload = JobPayload.Json(new AddNumbers(1, 2));
        await Jobs.EnqueueJobsAsync(
            tx,
            [
                .. Enumerable
                    .Range(0, 3)
                    .Select(i => new EnqueueJobRequest(TestNamespace, "add-numbers", payload, Lane: Unique($"lane-{i}"))),
            ],
            ct
        );
        await tx.RollbackAsync(ct);

        var staging = Assert.Single(plans, p => Text(p, "Query Text").Contains("batch_rows AS", StringComparison.Ordinal));
        var lanes = Assert.Single(Nodes(staging.GetProperty("Plan")), n => Text(n, "Alias") == "el");
        Assert.Equal(1, lanes.GetProperty("Actual Loops").GetDouble());
    }

    private static async Task ExecuteAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray().SelectMany(Nodes))
            {
                yield return child;
            }
        }
    }

    private static string Text(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";
}

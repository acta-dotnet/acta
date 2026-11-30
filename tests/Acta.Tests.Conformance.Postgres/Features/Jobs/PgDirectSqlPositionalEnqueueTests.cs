using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// Positional direct-SQL calls to <c>enqueue_job</c>, which work on PostgreSQL, YugabyteDB, and CockroachDB (where
/// PostgreSQL <c>=&gt;</c> named arguments are unsupported). Pins the positional SQL ABI documented in the operator
/// guide.
/// </summary>
[Deploys("add-numbers", "concurrency-limit-probe")]
public sealed class PgDirectSqlPositionalEnqueueTests : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgDirectSqlPositionalEnqueueTests>>
{
    [Fact(DisplayName = "Positional direct SQL enqueue defaults produce a visible and executable job")]
    public async Task Positional_sql_enqueue_defaults_run_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;

        var (jobId, jobRef, action) = await EnqueuePositionalAsync(
            """gen_random_uuid(), @namespace, @job, NULL, NULL, NULL, NULL, convert_to('{"left":1,"right":2}', 'UTF8')""",
            ct
        );

        Assert.Equal(1, action);
        var read = await ReadAsync(jobId, ct);
        Assert.Equal((jobRef, (byte)1, JobPriorityCode.Normal), (read.JobRef.Value, read.InputFormatId, read.Priority));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(TestNamespace, jobId, ct));
    }

    [Fact(DisplayName = "Positional direct SQL enqueue stores optional fields, tags, lane, and deduplicates on idempotency key")]
    public async Task Positional_sql_enqueue_stores_optional_fields_and_deduplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var givenRef = Guid.NewGuid();
        var idempotencyKey = Unique("pos-key");
        var correlationKey = Unique("pos-trace");
        var concurrencyKey = Unique("pos-conc");
        var lane = Unique("pos-lane");

        var args =
            $"'{givenRef}'::uuid, @namespace, @job, '{idempotencyKey}', '{correlationKey}', 70::smallint, "
            + "1::smallint, convert_to('{\"left\":2,\"right\":3}', 'UTF8'), "
            + $"'{concurrencyKey}', NULL, 3600, NULL, NULL, FALSE, "
            + $"ARRAY['region'], ARRAY['EU-West'], ARRAY['EU-WEST'], '{lane}'";

        var first = await EnqueuePositionalAsync(args, ct, "concurrency-limit-probe");
        var second = await EnqueuePositionalAsync(args, ct, "concurrency-limit-probe");

        Assert.Equal((first.JobId, givenRef, 1), first);
        Assert.Equal((first.JobId, givenRef, 2), second);

        var read = await ReadAsync(first.JobId, ct);
        Assert.Equal(
            (givenRef, idempotencyKey, correlationKey, concurrencyKey, JobPriorityCode.High, lane, (byte)1),
            (read.JobRef.Value, read.IdempotencyKey, read.CorrelationKey, read.ConcurrencyKey, read.Priority, read.Lane, read.InputFormatId)
        );
        Assert.True(read.NextRunAtUtc > read.CreatedAtUtc.AddMinutes(59), $"next run {read.NextRunAtUtc:O} is not an hour out");

        var tags = (await Operations.Tags.ListAsync(new ListTagsQuery(TagTarget.ForJob(JobLookup.ById(first.JobId))), ct)).Items;
        Assert.Equal(new ListTagsItem("region", "EU-West"), Assert.Single(tags));
    }

    [Fact(DisplayName = "Positional direct SQL enqueue refuses invalid priority bands and blank keys")]
    public async Task Positional_sql_enqueue_refuses_invalid_priority_and_blank_key()
    {
        var ct = TestContext.Current.CancellationToken;

        var badPriority = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueuePositionalAsync("gen_random_uuid(), @namespace, @job, NULL, NULL, 60::smallint", ct)
        );
        Assert.Contains("not a priority band", badPriority.MessageText, StringComparison.Ordinal);

        var blankKey = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueuePositionalAsync("gen_random_uuid(), @namespace, @job, '  '", ct)
        );
        Assert.Contains("a key is blank", blankKey.MessageText, StringComparison.Ordinal);
    }

    private async Task<GetJobResponse> ReadAsync(long jobId, CancellationToken ct) =>
        await Jobs.GetAsync(JobLookup.ById(jobId), ct) ?? throw new InvalidOperationException($"job {jobId} is not readable");

    private async Task<(long JobId, Guid JobRef, int Action)> EnqueuePositionalAsync(
        string positionalArgs,
        CancellationToken ct,
        string jobName = "add-numbers"
    )
    {
        await using var connection = new Npgsql.NpgsqlConnection(Schema.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ordinal, job_id, job_ref, action
            FROM {Schema.SchemaName}.enqueue_job({positionalArgs});
            """;
        command.Parameters.Add(new Npgsql.NpgsqlParameter("namespace", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = TestNamespace });
        command.Parameters.Add(new Npgsql.NpgsqlParameter("job", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = jobName });
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(0, reader.GetInt32(0));
        var row = (
            reader.GetInt64(1),
            reader.GetGuid(2),
            Convert.ToInt32(reader.GetValue(3), System.Globalization.CultureInfo.InvariantCulture)
        );
        Assert.False(await reader.ReadAsync(ct));
        return row;
    }
}

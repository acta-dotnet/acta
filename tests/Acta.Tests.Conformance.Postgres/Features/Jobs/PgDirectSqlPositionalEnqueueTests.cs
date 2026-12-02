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
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(jobId, ct));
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

        string Arguments(string jobRef) =>
            $"{jobRef}, @namespace, @job, '{idempotencyKey}', '{correlationKey}', 70::smallint, "
            + "1::smallint, convert_to('{\"left\":2,\"right\":3}', 'UTF8'), "
            + $"'{concurrencyKey}', NULL, 3600, NULL, NULL, FALSE, "
            + $"ARRAY['region'], ARRAY['EU-West'], ARRAY['EU-WEST'], '{lane}'";

        // A second call under the same key answers the first job, whatever ref it brings.
        var first = await EnqueuePositionalAsync(Arguments($"'{givenRef}'::uuid"), ct, "concurrency-limit-probe");
        var second = await EnqueuePositionalAsync(Arguments("gen_random_uuid()"), ct, "concurrency-limit-probe");

        Assert.Equal((first.JobId, givenRef, 1), first);
        Assert.Equal((first.JobId, givenRef, 2), second);

        var read = await ReadAsync(first.JobId, ct);
        Assert.Equal(
            (givenRef, idempotencyKey, correlationKey, concurrencyKey, JobPriorityCode.High, lane, (byte)1),
            (read.JobRef.Value, read.IdempotencyKey, read.CorrelationKey, read.ConcurrencyKey, read.Priority, read.Lane, read.InputFormatId)
        );
        Assert.True(read.NextRunAtUtc > read.CreatedAtUtc.AddMinutes(59), $"next run {read.NextRunAtUtc:O} is not an hour out");

        var tags = (await Jobs.Tags.ListAsync(new ListTagsQuery(TagTarget.ForJob(JobLookup.ById(first.JobId))), ct)).Items;
        Assert.Equal(new ListTagsItem("region", "EU-West"), Assert.Single(tags));
        var filter = new ListJobsQuery(TestNamespace, PageSize: 100, Tags: [new TagFilter("region", "eu-west")]);
        Assert.Contains((await Jobs.ListAsync(filter, ct)).Items, j => j.JobId == first.JobId);
    }

    [Fact(DisplayName = "Positional direct SQL enqueue refuses a priority that is not a band")]
    public async Task Positional_sql_enqueue_refuses_a_priority_outside_the_bands()
    {
        var ct = TestContext.Current.CancellationToken;

        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueuePositionalAsync("gen_random_uuid(), @namespace, @job, NULL, NULL, 60::smallint", ct)
        );

        Assert.Contains("not a priority band", refused.MessageText, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Positional direct SQL enqueue refuses a key that is empty or only spaces, whichever key it is")]
    [InlineData("p_idempotency_key", "")]
    [InlineData("p_correlation_key", "")]
    [InlineData("p_concurrency_key", "")]
    [InlineData("p_idempotency_key", "  ")]
    [InlineData("p_correlation_key", "  ")]
    [InlineData("p_concurrency_key", "  ")]
    public async Task Positional_sql_enqueue_refuses_a_blank_key(string parameter, string key)
    {
        var ct = TestContext.Current.CancellationToken;
        var skipped = parameter switch
        {
            "p_idempotency_key" => "",
            "p_correlation_key" => "NULL, ",
            _ => "NULL, NULL, NULL, NULL, NULL, ",
        };

        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueuePositionalAsync($"gen_random_uuid(), @namespace, @job, {skipped}'{key}'", ct)
        );

        Assert.Contains("a key is blank", refused.MessageText, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Positional direct SQL enqueue stores keys the API refuses, and the job is claimed, run, listed and read")]
    public async Task Positional_sql_enqueue_takes_keys_as_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (idempotencyKey, correlationKey, concurrencyKey) = (Unique("order 42"), Unique("trace 7"), Unique("tenant a"));

        var (jobId, _, _) = await EnqueuePositionalAsync(
            $"gen_random_uuid(), @namespace, @job, '{idempotencyKey}', '{correlationKey}', NULL, NULL, NULL, '{concurrencyKey}'",
            ct,
            "concurrency-limit-probe"
        );

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(jobId, ct));
        var read = await ReadAsync(jobId, ct);
        Assert.Equal((idempotencyKey, correlationKey, concurrencyKey), (read.IdempotencyKey, read.CorrelationKey, read.ConcurrencyKey));
        var listed = (await Jobs.ListAsync(new ListJobsQuery(TestNamespace, PageSize: 100), ct)).Items;
        Assert.Equal(idempotencyKey, Assert.Single(listed, j => j.JobId == jobId).IdempotencyKey);
    }

    [Fact(DisplayName = "Positional direct SQL enqueue holds a job until an explicit next run")]
    public async Task Positional_sql_enqueue_stores_an_explicit_next_run()
    {
        var ct = TestContext.Current.CancellationToken;

        var (jobId, _, _) = await EnqueuePositionalAsync(
            "gen_random_uuid(), @namespace, @job, NULL, NULL, NULL, NULL, NULL, NULL, now() + interval '1 hour'",
            ct
        );

        var read = await ReadAsync(jobId, ct);
        var wait = read.NextRunAtUtc - read.CreatedAtUtc;
        Assert.True(wait > TimeSpan.FromMinutes(59) && wait < TimeSpan.FromMinutes(61), $"the job waits {wait}, not an hour");
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, jobId, ct));
    }

    [Theory(DisplayName = "Positional direct SQL enqueue stores the input format, and with none given no input means none")]
    [InlineData("gen_random_uuid(), @namespace, @job", 0)]
    [InlineData("gen_random_uuid(), @namespace, @job, NULL, NULL, NULL, 2::smallint, convert_to('{\"left\":1,\"right\":2}', 'UTF8')", 2)]
    public async Task Positional_sql_enqueue_stores_the_input_format(string arguments, byte format)
    {
        var ct = TestContext.Current.CancellationToken;

        var (jobId, _, _) = await EnqueuePositionalAsync(arguments, ct);

        Assert.Equal(format, (await ReadAsync(jobId, ct)).InputFormatId);
    }

    [Fact(DisplayName = "Positional direct SQL enqueue places a child under its parent and tenant")]
    public async Task Positional_sql_enqueue_stores_parent_and_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parentTenant, childTenant) = (Unique("pos-tenant-a"), Unique("pos-tenant-b"));
        await Jobs.Tenants.RegisterAsync(parentTenant, ct: ct);
        await Jobs.Tenants.RegisterAsync(childTenant, ct: ct);
        const string upToTheParent = "gen_random_uuid(), @namespace, @job, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL";
        var parent = await EnqueuePositionalAsync($"{upToTheParent}, NULL, '{parentTenant}'", ct);

        // A child inherits its parent's tenant and may name another only with the override.
        var inherited = await EnqueuePositionalAsync($"{upToTheParent}, {parent.JobId}", ct);
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueuePositionalAsync($"{upToTheParent}, {parent.JobId}, '{childTenant}'", ct)
        );
        var moved = await EnqueuePositionalAsync($"{upToTheParent}, {parent.JobId}, '{childTenant}', TRUE", ct);

        Assert.Contains("ENQ_TENANT_MISMATCH", refused.MessageText, StringComparison.Ordinal);
        var (first, second) = (await ReadAsync(inherited.JobId, ct), await ReadAsync(moved.JobId, ct));
        Assert.Equal((parent.JobId, parentTenant), (first.ParentJobId, first.TenantName));
        Assert.Equal((parent.JobId, childTenant), (second.ParentJobId, second.TenantName));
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

using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// The published SQL door, <c>enqueue_job</c>, called as the operator guide's recipe calls it: every optional parameter
/// stores what the API field of its name reads back, and the routine stores a key as given, so the engine and the reads
/// take a stored key as stored.
/// </summary>
[Deploys("add-numbers", "concurrency-limit-probe")]
public sealed class PgDirectSqlEnqueueTests : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgDirectSqlEnqueueTests>>
{
    private const string Input = """p_input => convert_to('{"left":1,"right":2}', 'UTF8')""";

    private static void SkipNamedArgumentsOnCockroach() =>
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer == PgServer.CockroachDb,
            "CockroachDB does not support PostgreSQL named-argument (=>) syntax in function calls; positional coverage runs in PgDirectSqlPositionalEnqueueTests."
        );

    [Fact(DisplayName = "Documented direct SQL enqueue defaults produce a visible and executable job")]
    public async Task Sql_enqueue_is_visible_and_claimable_without_an_application_wake()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        var (jobId, jobRef, action) = await EnqueueAsync(Input, ct);

        Assert.Equal(1, action);
        var read = await ReadAsync(jobId, ct);
        Assert.Equal((jobRef, (byte)1, JobPriorityCode.Normal), (read.JobRef.Value, read.InputFormatId, read.Priority));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(jobId, ct));
    }

    [Fact(DisplayName = "A job enqueued from SQL with keys the API refuses is claimed, run, listed and read")]
    public async Task Keys_the_api_refuses_are_taken_as_stored()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        // No key the API takes holds a space; the routine stores what it is given, and the definition limits concurrency,
        // so the run takes a slot under the stored key.
        var (idempotencyKey, correlationKey, concurrencyKey) = (Unique("order 42"), Unique("trace 7"), Unique("tenant a"));
        var (jobId, _, _) = await EnqueueAsync(
            $"p_idempotency_key => '{idempotencyKey}', p_correlation_key => '{correlationKey}', p_concurrency_key => '{concurrencyKey}'",
            ct,
            "concurrency-limit-probe"
        );

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(jobId, ct));
        var read = await ReadAsync(jobId, ct);
        Assert.Equal((idempotencyKey, correlationKey, concurrencyKey), (read.IdempotencyKey, read.CorrelationKey, read.ConcurrencyKey));
        var listed = (await Jobs.ListAsync(new ListJobsQuery(TestNamespace, PageSize: 100), ct)).Items;
        Assert.Equal(idempotencyKey, Assert.Single(listed, j => j.JobId == jobId).IdempotencyKey);
    }

    [Fact(DisplayName = "A priority that is not a band is refused")]
    public async Task A_priority_outside_the_bands_is_refused()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        // The claim reads band by band, so a job stored between two bands would never be claimed.
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueueAsync("p_job_priority_code_override => 60::smallint", ct)
        );

        Assert.Contains("not a priority band", refused.MessageText, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "p_job_ref is the ref the job carries")]
    public async Task A_given_ref_is_stored()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;
        var given = Guid.NewGuid();

        var (jobId, jobRef, _) = await EnqueueAsync($"p_job_ref => '{given}'", ct);

        Assert.Equal((given, given), (jobRef, (await ReadAsync(jobId, ct)).JobRef.Value));
    }

    [Fact(DisplayName = "p_idempotency_key answers the first job to a second call")]
    public async Task A_repeated_key_answers_the_first_job()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("sql-key");

        var first = await EnqueueAsync($"p_idempotency_key => '{key}'", ct);
        var second = await EnqueueAsync($"p_idempotency_key => '{key}'", ct);

        Assert.Equal((first.JobId, first.JobRef, 2), second);
    }

    [Fact(DisplayName = "p_job_priority_code_override, p_correlation_key and p_lane_name are read back by the API")]
    public async Task Priority_correlation_and_lane_are_stored()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;
        var (lane, trace) = (Unique("sql-lane"), Unique("sql-trace"));

        var (jobId, _, _) = await EnqueueAsync(
            $"p_job_priority_code_override => 70::smallint, p_correlation_key => '{trace}', p_lane_name => '{lane}'",
            ct
        );

        var read = await ReadAsync(jobId, ct);
        Assert.Equal((JobPriorityCode.High, trace, lane), (read.Priority, read.CorrelationKey, read.Lane));
    }

    [Theory(DisplayName = "p_next_run_at_utc and p_delay_seconds hold the job until then")]
    [InlineData("p_next_run_at_utc => now() + interval '1 hour'")]
    [InlineData("p_delay_seconds => 3600")]
    public async Task A_future_run_is_stored(string argument)
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        var (jobId, _, _) = await EnqueueAsync(argument, ct);

        var read = await ReadAsync(jobId, ct);
        var wait = read.NextRunAtUtc - read.CreatedAtUtc;
        Assert.True(wait > TimeSpan.FromMinutes(59) && wait < TimeSpan.FromMinutes(61), $"the job waits {wait}, not an hour");
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, jobId, ct));
    }

    [Theory(DisplayName = "p_input_format_id is stored, and without it the input's presence decides the format")]
    [InlineData("", 0)]
    [InlineData(Input, 1)]
    [InlineData("p_input_format_id => 2::smallint, " + Input, 2)]
    public async Task The_input_format_is_stored(string arguments, byte format)
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        var (jobId, _, _) = await EnqueueAsync(arguments, ct);

        Assert.Equal(format, (await ReadAsync(jobId, ct)).InputFormatId);
    }

    [Fact(DisplayName = "p_tag_name, p_tag_value and p_tag_value_search store a tag the API reads and filters by")]
    public async Task Tags_are_stored()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        var (jobId, _, _) = await EnqueueAsync(
            "p_tag_name => ARRAY['region'], p_tag_value => ARRAY['EU-West'], p_tag_value_search => ARRAY['EU-WEST']",
            ct
        );

        var tags = (await Jobs.Tags.ListAsync(new ListTagsQuery(TagTarget.ForJob(JobLookup.ById(jobId))), ct)).Items;
        Assert.Equal(new ListTagsItem("region", "EU-West"), Assert.Single(tags));
        // The search value is the value trimmed and upper-cased, as the API writes it, so the API's filter finds the job.
        var filter = new ListJobsQuery(TestNamespace, PageSize: 100, Tags: [new TagFilter("region", "eu-west")]);
        Assert.Contains((await Jobs.ListAsync(filter, ct)).Items, j => j.JobId == jobId);
    }

    [Theory(DisplayName = "A key that is empty or only spaces is refused, since every later enqueue would share it")]
    [InlineData("p_idempotency_key", "")]
    [InlineData("p_correlation_key", "")]
    [InlineData("p_concurrency_key", "")]
    [InlineData("p_idempotency_key", "  ")]
    [InlineData("p_correlation_key", "  ")]
    [InlineData("p_concurrency_key", "  ")]
    public async Task A_blank_key_is_refused(string parameter, string key)
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;

        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => EnqueueAsync($"{parameter} => '{key}'", ct));

        Assert.Contains("a key is blank", refused.MessageText, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "p_parent_job_id, p_tenant_name and p_tenant_override place a child under its parent and tenant")]
    public async Task Parent_and_tenant_are_stored()
    {
        SkipNamedArgumentsOnCockroach();
        var ct = TestContext.Current.CancellationToken;
        var (parentTenant, childTenant) = (Unique("sql-tenant-a"), Unique("sql-tenant-b"));
        await Jobs.Tenants.RegisterAsync(parentTenant, ct: ct);
        await Jobs.Tenants.RegisterAsync(childTenant, ct: ct);
        var parent = await EnqueueAsync($"p_tenant_name => '{parentTenant}'", ct);

        // A child inherits its parent's tenant and may name another only with the override.
        var inherited = await EnqueueAsync($"p_parent_job_id => {parent.JobId}", ct);
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            EnqueueAsync($"p_parent_job_id => {parent.JobId}, p_tenant_name => '{childTenant}'", ct)
        );
        var moved = await EnqueueAsync(
            $"p_parent_job_id => {parent.JobId}, p_tenant_name => '{childTenant}', p_tenant_override => TRUE",
            ct
        );

        Assert.Contains("ENQ_TENANT_MISMATCH", refused.MessageText, StringComparison.Ordinal);
        var (first, second) = (await ReadAsync(inherited.JobId, ct), await ReadAsync(moved.JobId, ct));
        Assert.Equal((parent.JobId, parentTenant), (first.ParentJobId, first.TenantName));
        Assert.Equal((parent.JobId, childTenant), (second.ParentJobId, second.TenantName));
    }

    private async Task<GetJobResponse> ReadAsync(long jobId, CancellationToken ct) =>
        await Jobs.GetAsync(JobLookup.ById(jobId), ct) ?? throw new InvalidOperationException($"job {jobId} is not readable");

    // The recipe's call with more named arguments, and the row the routine answers.
    private async Task<(long JobId, Guid JobRef, int Action)> EnqueueAsync(
        string arguments,
        CancellationToken ct,
        string jobName = "add-numbers"
    )
    {
        await using var connection = new Npgsql.NpgsqlConnection(Schema.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ordinal, job_id, job_ref, action
            FROM {Schema.SchemaName}.enqueue_job(
                p_namespace_name => @namespace,
                p_job_name => @job{(arguments.Length == 0 ? "" : ", " + arguments)});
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

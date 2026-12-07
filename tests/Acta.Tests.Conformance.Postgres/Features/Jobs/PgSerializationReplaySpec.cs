using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// An owned batch the server aborts with a serialization failure (40001) is replayed whole and lands once. PostgreSQL
/// answers an owned call 40001 only under snapshot isolation, so the batch runs on sessions that start in REPEATABLE READ,
/// where a row a transaction changed and committed after the batch's snapshot aborts it. YugabyteDB and CockroachDB also
/// answer 40001 under READ COMMITTED, which only a run of the suite on them exercises.
/// </summary>
[Deploys("add-numbers")]
public sealed class PgSerializationReplaySpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgSerializationReplaySpec>>
{
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A batch aborted with 40001 reaches the caller after one attempt and writes nothing")]
    public async Task One_attempt_surfaces_the_serialization_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = SnapshotIsolatedHost(attempts: 1);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        var before = await ReadJobAsync(job.JobId, ct);

        var failed = await Assert.ThrowsAsync<PostgresException>(() => ReprioritizeBehindACommittedWriteAsync(host, job, ct));

        Assert.Equal(PostgresErrorCodes.SerializationFailure, failed.SqlState);
        Assert.Equal(before.Priority, (await ReadJobAsync(job.JobId, ct)).Priority);
        Assert.Equal(0, await CountEventsAsync(job.JobId, EventCode.JobReprioritized, ct));
    }

    [Fact(DisplayName = "A batch aborted with 40001 is replayed and applies once")]
    public async Task A_second_attempt_replays_the_batch_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = SnapshotIsolatedHost(attempts: 2);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        var before = await ReadJobAsync(job.JobId, ct);

        Assert.Equal(ControlAction.Applied, (await ReprioritizeBehindACommittedWriteAsync(host, job, ct)).Action);

        var after = await ReadJobAsync(job.JobId, ct);
        Assert.Equal(JobPriorityCode.Critical, after.Priority);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(1, await CountEventsAsync(job.JobId, EventCode.JobReprioritized, ct));
    }

    /// <summary>A host on this spec's schema whose sessions start in REPEATABLE READ, retrying up to <paramref name="attempts"/>.</summary>
    private ServiceProvider SnapshotIsolatedHost(int attempts)
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "The 40001 forced here is PostgreSQL's REPEATABLE READ answer; the other servers meet 40001 under READ COMMITTED."
        );
        var connectionString = new NpgsqlConnectionStringBuilder(IntegrationConfig.PostgresConnectionString)
        {
            Timeout = (int)SpecWaits.Gate.TotalSeconds,
            Options = @"-c default_transaction_isolation=repeatable\ read",
        }.ConnectionString;
        var services = new ServiceCollection();
        services.UseActa(j =>
            j.UsePostgres(o =>
            {
                o.ConnectionString = connectionString;
                o.Schema = Schema.SchemaName;
                o.Advanced.DeadlockRetryAttempts = attempts;
                o.Advanced.CommandTimeout = SpecWaits.Gate;
            })
        );
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>
    /// Reprioritizes <paramref name="job"/> on <paramref name="host"/> once its batch is blocked on the job's row behind an
    /// open write, and commits that write, which the batch's snapshot cannot see.
    /// </summary>
    private async Task<ReprioritizeJobResponse> ReprioritizeBehindACommittedWriteAsync(
        ServiceProvider host,
        EnqueueJobResponse job,
        CancellationToken ct
    )
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var write = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = write;
            cmd.CommandText = $"UPDATE {Db.Schema}.jobs_state SET modified_at_utc = now() WHERE job_id = {job.JobId}";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }

        var reprioritized = host.GetRequiredService<IJobs>().ReprioritizeAsync(job, JobPriorityCode.Critical, ct: ct);
        await LockWaitProbe.WaitAsync(Db, "reprioritize_job_lock", LockWait.Row, reprioritized, write, ct);
        await write.CommitAsync(ct);
        return await reprioritized;
    }
}

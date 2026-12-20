using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// PostgreSQL checks a foreign key again when a transaction writes a referencing row it has already written, and the
/// check asks for the key of the row named. A statement that locks a <c>jobs</c> row without deleting it therefore asks
/// <c>FOR NO KEY UPDATE</c>, which that check passes (docs/sql-internals.md, "Job lock order").
/// </summary>
[Deploys("add-numbers")]
public sealed class PgJobKeyLockSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgJobKeyLockSpec>>
{
    private static readonly JobPayload Payload = JobPayload.Json(new AddNumbers(1, 2));

    [Theory(
        DisplayName = "A transaction that writes a parent's state row twice does not wait for an open transaction that enqueued the parent's child"
    )]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_enqueue_holds_its_parent_without_holding_its_key(bool batch)
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload), ct);
        await using var applicationConnection = await Db.OpenConnectionAsync(ct);
        await using var application = await applicationConnection.BeginTransactionAsync(ct);
        var child = new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, ParentJobId: parent.JobId);
        if (batch)
        {
            await Jobs.EnqueueJobsAsync(application, [child, child], ct);
        }
        else
        {
            await Jobs.EnqueueAsync(application, child, ct);
        }

        // An engine pass that writes the state row twice: the second write is the one that checks fk_jobs_state_jobs again.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var pass = await connection.BeginTransactionAsync(ct);
        foreach (
            var sql in new[]
            {
                $"SET LOCAL lock_timeout = {(int)SpecWaits.Gate.TotalMilliseconds}",
                $"UPDATE {Db.Qualify("jobs_state")} SET failure_count = failure_count WHERE job_id = {parent.JobId}",
                $"UPDATE {Db.Qualify("jobs_state")} SET failure_count = failure_count WHERE job_id = {parent.JobId}",
            }
        )
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = pass;
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}

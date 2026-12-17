using System.Globalization;
using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Jobs;

/// <summary>
/// SQL Server transaction-count ownership: the <c>enqueue_job</c>/<c>enqueue_jobs</c> procedures capture
/// their entry <c>@@TRANCOUNT</c> and start, commit, or roll back a transaction only when they entered with
/// none. Inside a caller transaction they neither commit nor roll back it - the caller owns completion. On a
/// database rejection <c>XACT_ABORT</c> terminates the caller transaction, so the caller cannot commit the
/// business work either. Provider-specific, so it lives in the SQL Server head.
/// </summary>
[Deploys("add-numbers")]
public sealed class SqlServerTransactionOwnershipTests
    : ActaRuntimeTestBase<SqlServerConformanceFixture, JobsOf<SqlServerTransactionOwnershipTests>>
{
    // A fact holds a caller's uncommitted job until an owned enqueue waits on its key, which would stall any spec that scans jobs.
    protected override bool OwnSchema => true;

    private const string ProbeTable = "acta_txn_own_probe";

    [Fact(DisplayName = "The enqueue procedure joins the caller transaction and does not commit it")]
    public async Task Procedure_does_not_commit_the_caller_transaction()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = new SqlConnection(ConnectionString());
        await conn.OpenAsync(ct);

        EnqueueJobResponse outcome;
        await using (var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct))
        {
            outcome = await Jobs.EnqueueAsync(tx, Request(), ct);
            Assert.Equal(EnqueueJobAction.Inserted, outcome.Action);

            // The procedure entered with an open transaction, so it ran the inserts but skipped its own
            // COMMIT: the caller's transaction count is still 1 and completion remains the caller's.
            Assert.Equal(1, await TrancountAsync(conn, tx, ct));

            await tx.RollbackAsync(ct);
        }

        // Because the procedure did not commit, the caller's rollback discarded the provisional job.
        Assert.Null((await Jobs.GetStatusAsync(outcome, ct))?.Status);
    }

    [Fact(DisplayName = "A database rejection under XACT_ABORT terminates the caller transaction and persists nothing")]
    public async Task Rejection_terminates_the_caller_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = Unique("mssql-own-reject");

        await using var conn = new SqlConnection(ConnectionString());
        await conn.OpenAsync(ct);
        var probe = await Fixture.EnsureBusinessProbeTableAsync(conn, Schema.SchemaName, ProbeTable);

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await InsertBusinessRowAsync(conn, tx, probe, marker, ct);

        // An unknown job is a database-level rejection: the procedure THROWs and, under XACT_ABORT, SQL
        // Server terminates the whole caller transaction rather than letting Acta complete it.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await Jobs.EnqueueAsync(tx, new EnqueueJobRequest(TestNamespace, "no-such-job", JobPayload.None), ct)
        );

        // The transaction is gone (count 0), so the business write it carried never commits.
        Assert.Equal(0, await TrancountAsync(conn, null, ct));
        Assert.Equal(0, await CountBusinessRowsAsync(conn, probe, marker, ct));
    }

    [Fact(
        DisplayName = "Acta-owned keyed enqueues wait for a caller transaction's uncommitted key and deduplicate across single, plain batch, and laned batch paths"
    )]
    public async Task Owned_keyed_enqueues_wait_for_a_caller_transaction_key()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = new SqlConnection(ConnectionString());
        await conn.OpenAsync(ct);
        var probe = await Fixture.EnsureBusinessProbeTableAsync(conn, Schema.SchemaName, ProbeTable);

        // A caller transaction holds the key's job uncommitted. Every Acta-owned keyed path (enqueue_job, enqueue_jobs
        // plain, enqueue_jobs laned) must wait on that row and then find it, never insert a second job.
        var paths = new (string Name, Func<string, Task<(long JobId, JobRef JobRef, EnqueueJobAction Action)>> OwnedCall)[]
        {
            ("single", async key =>
            {
                var r = await Jobs.EnqueueAsync(Request(key), ct);
                return (r.JobId, r.JobRef, r.Action);
            }),
            ("plain-batch", async key =>
            {
                var r = (await Jobs.EnqueueJobsAsync([Request(key), Request(Unique("companion"))], ct)).Jobs[0];
                return (r.JobId, r.JobRef, r.Action);
            }),
            ("laned-batch", async key =>
            {
                var r = (
                    await Jobs.EnqueueJobsAsync(
                        [Request(key, lane: Unique("lane")), Request(Unique("companion"), lane: Unique("lane"))],
                        ct
                    )
                ).Jobs[0];
                return (r.JobId, r.JobRef, r.Action);
            }),
        };

        foreach (var (name, ownedCall) in paths)
        {
            var key = Unique($"txn-owned-{name}");
            var marker = Unique($"marker-{name}");

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            await InsertBusinessRowAsync(conn, tx, probe, marker, ct);
            var callerOutcome = await Jobs.EnqueueAsync(tx, Request(key), ct);
            Assert.Equal(EnqueueJobAction.Inserted, callerOutcome.Action);

            var ownedTask = ownedCall(key);
            await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, ownedTask, tx, ct);
            Assert.Equal(1, await TrancountAsync(conn, tx, ct));
            await tx.CommitAsync(ct);

            var ownedOutcome = await ownedTask;
            Assert.Equal(EnqueueJobAction.Deduplicated, ownedOutcome.Action);
            Assert.Equal(callerOutcome.JobId, ownedOutcome.JobId);
            Assert.Equal(callerOutcome.JobRef, ownedOutcome.JobRef);
            Assert.Equal(1, await CountBusinessRowsAsync(conn, probe, marker, ct));
        }
    }

    [Fact(
        DisplayName = "Concurrent caller-tx and Acta-owned keyed enqueues land one job; the loser of the key race gets a retryable error, never a duplicate key"
    )]
    public async Task Concurrent_caller_tx_and_owned_keyed_enqueues_never_fail()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var setupConn = new SqlConnection(ConnectionString());
        await setupConn.OpenAsync(ct);
        var probe = await Fixture.EnsureBusinessProbeTableAsync(setupConn, Schema.SchemaName, ProbeTable);

        for (var i = 0; i < 12; i++)
        {
            var key = Unique($"race-key-{i}");
            var marker = Unique($"race-marker-{i}");
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var callerTask = Task.Run(
                async () =>
                {
                    // Acta never retries a caller's transaction: one that stored the same new key a moment after the
                    // owned enqueue fails with 51205, as a deadlock victim does, and its retry finds the job.
                    while (true)
                    {
                        await using var conn = new SqlConnection(ConnectionString());
                        await conn.OpenAsync(ct);
                        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                        await InsertBusinessRowAsync(conn, tx, probe, marker, ct);
                        await start.Task;
                        try
                        {
                            var res = await Jobs.EnqueueAsync(tx, Request(key), ct);
                            await tx.CommitAsync(ct);
                            return (res.JobId, res.JobRef, res.Action);
                        }
                        catch (SqlException ex) when (ex.Number is 51205 or 1205) { }
                    }
                },
                ct
            );

            var ownedTask = Task.Run(
                async () =>
                {
                    await start.Task;
                    // This suite runs without Acta's deadlock retry, which retries an owned call's 51205; the loop
                    // stands in for it.
                    while (true)
                    {
                        try
                        {
                            if (i % 2 == 0)
                            {
                                var r = await Jobs.EnqueueAsync(Request(key), ct);
                                return (r.JobId, r.JobRef, r.Action);
                            }

                            var b = (await Jobs.EnqueueJobsAsync([Request(key), Request(Unique("race-companion"))], ct)).Jobs[0];
                            return (b.JobId, b.JobRef, b.Action);
                        }
                        catch (SqlException ex) when (ex.Number == 51205) { }
                    }
                },
                ct
            );

            start.SetResult();
            var results = await Task.WhenAll(callerTask, ownedTask);

            Assert.Single(results, r => r.Action == EnqueueJobAction.Inserted);
            Assert.Single(results, r => r.Action == EnqueueJobAction.Deduplicated);
            Assert.Equal(results[0].JobId, results[1].JobId);
            Assert.Equal(results[0].JobRef, results[1].JobRef);
            Assert.Equal(1, await CountBusinessRowsAsync(setupConn, probe, marker, ct));
        }

        // Also exercise opposite key/lane ordering across concurrent keyed laned batches (AB/BA deadlock guard).
        var laneA = Unique("abba-lane-a");
        var laneB = Unique("abba-lane-b");
        for (var i = 0; i < 8; i++)
        {
            var key1 = Unique($"abba-k1-{i}");
            var key2 = Unique($"abba-k2-{i}");
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var t1 = Task.Run(
                async () =>
                {
                    await gate.Task;
                    return (await Jobs.EnqueueJobsAsync([Request(key1, laneA), Request(key2, laneB)], ct)).Jobs;
                },
                ct
            );
            var t2 = Task.Run(
                async () =>
                {
                    await gate.Task;
                    return (await Jobs.EnqueueJobsAsync([Request(key2, laneB), Request(key1, laneA)], ct)).Jobs;
                },
                ct
            );

            gate.SetResult();
            var batches = await Task.WhenAll(t1, t2);
            Assert.Equal(batches[0][0].JobId, batches[1][1].JobId);
            Assert.Equal(batches[0][1].JobId, batches[1][0].JobId);
        }
    }

    [Fact(
        DisplayName = "A collision on the idempotency index raises the retryable 51205; one on another unique index stays a duplicate-key error"
    )]
    public async Task Only_an_idempotency_key_collision_raises_51205()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = new SqlConnection(ConnectionString());
        await conn.OpenAsync(ct);

        // Called directly, enqueue_jobs skips the handler's same-batch key check, so two rows of one batch collide in
        // the insert exactly as two writers storing one new key at once do.
        var key = Unique("same-key");
        var sameKey = await Assert.ThrowsAsync<SqlException>(() => EnqueueTwoAsync(conn, key, key, sameRef: false, ct));
        Assert.Equal(51205, sameKey.Number);

        var sameRef = await Assert.ThrowsAsync<SqlException>(() =>
            EnqueueTwoAsync(conn, Unique("ref-a"), Unique("ref-b"), sameRef: true, ct)
        );
        Assert.Equal(2601, sameRef.Number);
    }

    private async Task EnqueueTwoAsync(SqlConnection conn, string firstKey, string secondKey, bool sameRef, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            DECLARE @b {Schema.SchemaName}.enqueue_jobs, @t {Schema.SchemaName}.enqueue_tags, @ref UNIQUEIDENTIFIER = NEWID();
            INSERT INTO @b (ordinal, job_ref, namespace_name, job_name, idempotency_key, input_format_id, tenant_override)
            VALUES
                (0, @ref, @ns, 'add-numbers', @k0, 0, 0),
                (1, CASE WHEN @same_ref = 1 THEN @ref ELSE NEWID() END, @ns, 'add-numbers', @k1, 0, 0);
            EXEC {Schema.SchemaName}.enqueue_jobs @p_batch = @b, @p_tags = @t, @p_has_tags = 0;
            """;
        cmd.Parameters.Add(new SqlParameter("@ns", TestNamespace));
        cmd.Parameters.Add(new SqlParameter("@k0", firstKey));
        cmd.Parameters.Add(new SqlParameter("@k1", secondKey));
        cmd.Parameters.Add(new SqlParameter("@same_ref", sameRef));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ConnectionString() =>
        new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true }.ConnectionString;

    private EnqueueJobRequest Request(string? idempotencyKey = null, string? lane = null) =>
        new(
            TestNamespace,
            "add-numbers",
            JobPayload.CopyBytes(JobPayloadFormat.Json, "{\"left\":1,\"right\":1}"u8.ToArray()),
            IdempotencyKey: idempotencyKey,
            Lane: lane
        );

    private static async Task<int> TrancountAsync(SqlConnection conn, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT @@TRANCOUNT;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task InsertBusinessRowAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string probe,
        string marker,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {probe} (marker) VALUES (@marker)";
        cmd.Parameters.Add(new SqlParameter("@marker", marker));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> CountBusinessRowsAsync(SqlConnection conn, string probe, string marker, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {probe} WHERE marker = @marker";
        cmd.Parameters.Add(new SqlParameter("@marker", marker));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}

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
        DisplayName = "Acta-owned keyed enqueues serialize with caller-transaction dedup locks across single, plain batch, and laned batch paths"
    )]
    public async Task Owned_keyed_enqueues_serialize_with_caller_transaction_dedup_locks()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = new SqlConnection(ConnectionString());
        await conn.OpenAsync(ct);
        var nsId = await GetNamespaceIdAsync(conn, TestNamespace, ct);
        var probe = await Fixture.EnsureBusinessProbeTableAsync(conn, Schema.SchemaName, ProbeTable);

        // Deterministically hold the exact dedup app-lock in a caller transaction before inserting into jobs,
        // simulating the window between a caller-tx lock/probe and its insert. Every Acta-owned keyed path
        // (enqueue_job, enqueue_jobs plain, enqueue_jobs non-plain laned) must wait instead of racing ahead.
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
            var resource = $"{Schema.SchemaName}.dedup:n{nsId}:{key}";

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            await AcquireDedupAppLockAsync(conn, tx, resource, ct);
            await InsertBusinessRowAsync(conn, tx, probe, marker, ct);

            var ownedTask = ownedCall(key);
            await Task.Delay(300, ct);
            Assert.False(ownedTask.IsCompleted, $"Owned {name} keyed enqueue bypassed caller-tx dedup app-lock.");

            // Re-entrant app-lock inside the same caller tx succeeds, inserts the job, and commits cleanly.
            var callerOutcome = await Jobs.EnqueueAsync(tx, Request(key), ct);
            Assert.Equal(EnqueueJobAction.Inserted, callerOutcome.Action);
            Assert.Equal(1, await TrancountAsync(conn, tx, ct));
            await tx.CommitAsync(ct);

            var ownedOutcome = await ownedTask;
            Assert.Equal(EnqueueJobAction.Deduplicated, ownedOutcome.Action);
            Assert.Equal(callerOutcome.JobId, ownedOutcome.JobId);
            Assert.Equal(callerOutcome.JobRef, ownedOutcome.JobRef);
            Assert.Equal(1, await CountBusinessRowsAsync(conn, probe, marker, ct));
        }
    }

    [Fact(DisplayName = "Concurrent caller-tx and Acta-owned keyed enqueues never fail with duplicate-key errors or deadlocks")]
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
                    await using var conn = new SqlConnection(ConnectionString());
                    await conn.OpenAsync(ct);
                    await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                    await InsertBusinessRowAsync(conn, tx, probe, marker, ct);
                    await start.Task;
                    var res = await Jobs.EnqueueAsync(tx, Request(key), ct);
                    await tx.CommitAsync(ct);
                    return (res.JobId, res.JobRef, res.Action);
                },
                ct
            );

            var ownedTask = Task.Run(
                async () =>
                {
                    await start.Task;
                    if (i % 2 == 0)
                    {
                        var r = await Jobs.EnqueueAsync(Request(key), ct);
                        return (r.JobId, r.JobRef, r.Action);
                    }

                    var b = (await Jobs.EnqueueJobsAsync([Request(key), Request(Unique("race-companion"))], ct)).Jobs[0];
                    return (b.JobId, b.JobRef, b.Action);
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

    private async Task<int> GetNamespaceIdAsync(SqlConnection conn, string namespaceName, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT namespace_id FROM {Schema.SchemaName}.namespaces WHERE namespace_name = @ns";
        cmd.Parameters.Add(new SqlParameter("@ns", namespaceName));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task AcquireDedupAppLockAsync(SqlConnection conn, SqlTransaction tx, string resource, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DECLARE @r INT; EXEC @r = sp_getapplock @res, 'Exclusive', 'Transaction', -1; SELECT @r;";
        cmd.Parameters.Add(new SqlParameter("@res", resource));
        var code = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        Assert.True(code >= 0, $"sp_getapplock failed with code {code}");
    }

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

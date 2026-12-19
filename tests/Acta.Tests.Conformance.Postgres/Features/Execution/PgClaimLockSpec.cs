using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Execution;

/// <summary>
/// The turn <c>claim_jobs</c> takes in its namespace (docs/sql-internals.md, "Claim lock"). Claims are exclusive without
/// it, so a claim that stopped taking it, or that read its instant before the wait, would only be slower or later.
/// </summary>
[Deploys("add-numbers")]
public sealed class PgClaimLockSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgClaimLockSpec>>
{
    [Fact(DisplayName = "On native PostgreSQL a claim waits its turn in the namespace and then takes a job enqueued while it waited")]
    public async Task A_claim_that_waited_its_turn_takes_what_came_due_meanwhile()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "CockroachDB and YugabyteDB take no claim lock (docs/sql-internals.md, \"Claim lock\")."
        );
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await using (var hold = connection.CreateCommand())
        {
            hold.Transaction = holder;
            hold.CommandText = $"SELECT pg_advisory_xact_lock({AdvisoryLockKey.Claims(Db.Schema)}, {ns})";
            await hold.ExecuteNonQueryAsync(ct);
        }

        var claiming = Services
            .GetRequiredService<ExecutionOperations>()
            .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: 8), 30, ct);
        await LockWaitProbe.WaitAsync(Db, "claim_jobs", LockWait.ApplicationLock, claiming, holder, ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))),
            ct
        );
        await holder.RollbackAsync(ct);

        Assert.Equal(enqueued.JobId, Assert.Single((await claiming).Jobs).JobId);
    }
}

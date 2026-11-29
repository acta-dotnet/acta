using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Storage;

/// <summary>
/// The schedule lock <c>StartDeployment</c> takes on a namespace is exclusive: a deploy waits for an admission's shared
/// hold, and goes on once the holder's transaction ends.
/// </summary>
public sealed class PgStartDeploymentLockSpec : ActaStorageTestBase<PgConformanceFixture>
{
    [Fact(DisplayName = "A start waits for its namespace's schedule lock while another session holds it, and goes on once it is released")]
    public async Task A_start_waits_for_the_namespace_schedule_lock_another_session_holds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var holderConnection = await Db.OpenConnectionAsync(ct);
        await using var holder = await holderConnection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, holderConnection, holder, TestNamespaceId, exclusive: false, ct);

        var starting = StartAsync(ct);
        await LockWaitProbe.WaitAsync(Db, "start_deployment_lock", LockWait.ApplicationLock, starting, holder, ct);
        await holder.RollbackAsync(ct);

        Assert.Equal(TestNamespaceId, (await starting.WaitAsync(SpecWaits.Gate, ct)).NamespaceId);
    }

    private async Task<StartDeploymentRow> StartAsync(CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        var deployments = Services.GetRequiredService<DeploymentsOperations>();
        return await InCallerTransactionAsync(
            connection,
            async transaction =>
                Assert.Single((await deployments.StartDeploymentAsync(transaction, [TestNamespace], "1.0.0", ct)).Namespaces),
            ct
        );
    }
}

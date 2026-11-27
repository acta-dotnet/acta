using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Storage;

/// <summary>
/// The schedule lock <c>SuspendNamespace</c> and <c>UpdateDefinitionOverrides</c> take on a namespace is exclusive: each
/// waits for an admission's shared hold, and goes on once the holder's transaction ends.
/// </summary>
[Deploys("add-numbers")]
public sealed class PgExclusiveScheduleLockSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgExclusiveScheduleLockSpec>>
{
    [Fact(
        DisplayName = "A suspension waits for its namespace's schedule lock while another session holds it, and applies once it is released"
    )]
    public async Task A_suspension_waits_for_the_schedule_lock_another_session_holds()
    {
        var ct = TestContext.Current.CancellationToken;

        var suspended = await UnderScheduleLockAsync(
            "suspend_namespace_lock",
            () => Operations.Namespaces.SuspendAsync(TestNamespace, ct: ct),
            ct
        );

        Assert.Equal(ControlAction.Applied, suspended.Action);
    }

    [Fact(
        DisplayName = "An override waits for its namespace's schedule lock while another session holds it, and applies once it is released"
    )]
    public async Task An_override_waits_for_the_schedule_lock_another_session_holds()
    {
        var ct = TestContext.Current.CancellationToken;
        var definition = await Operations.Definitions.GetAsync(TestNamespace, "add-numbers", ct);

        var updated = await UnderScheduleLockAsync(
            "update_definition_overrides_lock",
            () =>
                Operations.Definitions.UpdateOverridesAsync(
                    TestNamespace,
                    "add-numbers",
                    definition!.Version,
                    new DefinitionPolicyOverrides(MaxAttempts: 7),
                    ct: ct
                ),
            ct
        );

        Assert.Equal((ControlAction.Applied, definition!.Version + 1), (updated.Action, updated.Version));
    }

    private async Task<T> UnderScheduleLockAsync<T>(string sqlFragment, Func<Task<T>> act, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, connection, holder, Runtime.RegisteredNamespaceIds[TestNamespace], exclusive: false, ct);

        var acting = act();
        await LockWaitProbe.WaitAsync(Db, sqlFragment, LockWait.ApplicationLock, acting, holder, ct);
        await holder.RollbackAsync(ct);
        return await acting.WaitAsync(SpecWaits.Gate, ct);
    }
}

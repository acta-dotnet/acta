using System.Globalization;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Tenants;

/// <summary>
/// PostgreSQL answers a statement from the snapshot it began with. A registration that waited behind another's insert
/// of its name skips its own row and cannot see the other's, so that run reads no tenant.
/// </summary>
public sealed class PgRegisterTenantSnapshotTests : ActaStorageTestBase<PgConformanceFixture>
{
    // Its own schema, so no other test draws from the tenant id sequence the second fact reads.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A registration that waited behind an insert of its name answers already-in-state with that tenant's id")]
    public async Task A_registration_behind_an_insert_of_its_name_answers_that_tenant()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("tenant-race").ToLowerInvariant();

        // The holder is a registration in flight: it has inserted the name and not committed.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        int inserted;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = holder;
            cmd.CommandText =
                $"INSERT INTO {Db.Qualify("tenants")} (tenant_name, tenant_status_code, created_at_utc, modified_at_utc, version) "
                + $"VALUES ('{name}', {(byte)TenantStatus.Active}, now(), now(), 0) RETURNING tenant_id";
            inserted = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var registering = Services.GetRequiredService<IJobs>().Tenants.RegisterAsync(name, ct: ct);
        await LockWaitProbe.WaitAsync(Db, "WITH created AS", LockWait.Row, registering, holder, ct);
        await holder.CommitAsync(ct);

        var registered = await registering.WaitAsync(SpecWaits.Gate, ct);
        Assert.Equal(new RegisterTenantResponse(inserted, name, ControlAction.AlreadyInState), registered);
    }

    [Fact(DisplayName = "Registering a tenant that is already there takes no tenant id")]
    public async Task A_repeated_registration_takes_no_tenant_id()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer == PgServer.YugabyteDb,
            "YugabyteDB hands each connection a block of ids, so two registrations need not take neighbouring ones."
        );
        var ct = TestContext.Current.CancellationToken;
        var tenants = Services.GetRequiredService<IJobs>().Tenants;
        const int Repeats = 8;

        var first = await tenants.RegisterAsync(Unique("tenant-first").ToLowerInvariant(), ct: ct);
        for (var i = 0; i < Repeats; i++)
        {
            Assert.Equal(first with { Action = ControlAction.AlreadyInState }, await tenants.RegisterAsync(first.TenantName, ct: ct));
        }
        var next = await tenants.RegisterAsync(Unique("tenant-next").ToLowerInvariant(), ct: ct);

        Assert.Equal(first.TenantId + 1, next.TenantId);
    }
}

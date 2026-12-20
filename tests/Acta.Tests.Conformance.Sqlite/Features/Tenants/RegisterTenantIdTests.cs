using Acta.Tests.Conformance.Sqlite.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Sqlite.Features.Tenants;

/// <summary>
/// SQLite draws an AUTOINCREMENT id before it finds the name taken, so a registration inserts only when the name is
/// absent.
/// </summary>
public sealed class RegisterTenantIdTests : ActaStorageTestBase<SqliteConformanceFixture>
{
    // A schema of its own, which on SQLite only this gives, so no other test takes a tenant id between the two the fact
    // compares.
    protected override bool OwnLedger => true;

    [Fact(DisplayName = "Registering a tenant that is already there takes no tenant id on SQLite")]
    public async Task A_repeated_registration_takes_no_tenant_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenants = Services.GetRequiredService<IJobs>().Tenants;

        var first = await tenants.RegisterAsync(Unique("tenant-first").ToLowerInvariant(), ct: ct);
        Assert.Equal(first with { Action = ControlAction.AlreadyInState }, await tenants.RegisterAsync(first.TenantName, ct: ct));
        var next = await tenants.RegisterAsync(Unique("tenant-next").ToLowerInvariant(), ct: ct);

        Assert.Equal(first.TenantId + 1, next.TenantId);
    }
}

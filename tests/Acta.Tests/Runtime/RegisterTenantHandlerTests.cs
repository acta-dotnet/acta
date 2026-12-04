using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The registration's second run, with a session that answers as PostgreSQL does when another registration inserts the
/// name and commits while the statement runs. <c>PgRegisterTenantSnapshotTests</c> drives that on the database; these
/// pin that the handler runs twice and stops there.
/// </summary>
public sealed class RegisterTenantHandlerTests
{
    [Fact]
    public async Task A_registration_that_reads_no_tenant_runs_once_more_and_answers_the_winner()
    {
        var answers = new Queue<RegisterTenantResponse?>([null, new RegisterTenantResponse(7, "acme", ControlAction.AlreadyInState)]);
        var session = new ScriptedSession(_ => answers.Dequeue());
        await using var services = session.Services();

        var registered = await services
            .GetRequiredService<IJobs>()
            .Tenants.RegisterAsync("acme", ct: TestContext.Current.CancellationToken);

        Assert.Equal(new RegisterTenantResponse(7, "acme", ControlAction.AlreadyInState), registered);
        Assert.Equal(["RegisterTenant", "RegisterTenant"], session.Calls.Select(call => call.Stem));
    }

    [Fact]
    public async Task A_registration_that_reads_no_tenant_twice_fails()
    {
        var session = new ScriptedSession(static _ => null);
        await using var services = session.Services();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.GetRequiredService<IJobs>().Tenants.RegisterAsync("acme", ct: TestContext.Current.CancellationToken)
        );
        Assert.Equal(2, session.Calls.Count);
    }
}

namespace Acta;

/// <summary>
/// <see cref="ITenants.ResumeAsync"/>: canonicalizes the name and stamps the operator; the SQL does the rest.
/// An applied resume wakes admitters so any schedules targeting this tenant evaluate immediately.
/// </summary>
internal sealed class ResumeTenantHandler(IDbSession session, WorkerWakeupPublisher wakeup)
{
    public async Task<ResumeTenantResponse> HandleAsync(ResumeTenantCommand command, CancellationToken ct)
    {
        var name = NameSyntax.CanonicalizeDataName(command.TenantName, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true);

        var response = await session.ExecuteOneAsync(
            new StoreCommand("ResumeTenant"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, name);
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<ResumeTenantResponse>(),
            ct
        );
        await JobControl.WakeWorkersIfAsync(wakeup, response.Action == ControlAction.Applied, ct);
        return response;
    }
}

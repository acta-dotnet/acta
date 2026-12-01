namespace Acta;

/// <summary><see cref="INamespaces.SuspendAsync"/>: checks the name and stamps the operator; the SQL does the rest.</summary>
internal sealed class SuspendNamespaceHandler(IDbSession session)
{
    public async Task<SuspendNamespaceResponse> HandleAsync(SuspendNamespaceCommand command, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(command.NamespaceName, "jobNamespace", reserveSystem: true);

        return await session.ExecuteOneAsync(
            new StoreCommand("SuspendNamespace"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NamespaceName, name));
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<SuspendNamespaceResponse>(),
            ct
        );
    }
}

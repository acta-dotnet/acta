namespace Acta;

/// <summary><see cref="INamespaces.UpdateAsync"/>: checks the name and the text fields and stamps the operator; the SQL does the rest.</summary>
internal sealed class UpdateNamespaceHandler(IDbSession session)
{
    public async Task<UpdateNamespaceResponse> HandleAsync(UpdateNamespaceCommand command, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(command.NamespaceName, "jobNamespace", reserveSystem: true);
        CatalogValidation.ValidateNamespace(command.OwnerTeam, command.Description);

        return await session.ExecuteOneAsync(
            new StoreCommand("UpdateNamespace"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NamespaceName, name));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Namespace.OwnerTeam, command.OwnerTeam));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Namespace.Description, command.Description));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.ExpectedRowVersion, command.ExpectedVersion));
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<UpdateNamespaceResponse>(),
            ct
        );
    }
}

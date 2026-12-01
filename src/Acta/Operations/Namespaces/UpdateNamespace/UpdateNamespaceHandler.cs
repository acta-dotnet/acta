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
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, name);
                cmd.Add(session.Dialect, ActaSchema.Namespace.OwnerTeam, command.OwnerTeam);
                cmd.Add(session.Dialect, ActaSchema.Namespace.Description, command.Description);
                cmd.Add(session.Dialect, ActaSchema.Sql.ExpectedRowVersion, command.ExpectedVersion);
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<UpdateNamespaceResponse>(),
            ct
        );
    }
}

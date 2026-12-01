namespace Acta;

/// <summary><see cref="INamespaces.GetAsync"/>: canonicalizes the name, then one point read.</summary>
internal sealed class GetNamespaceHandler(IDbSession session)
{
    public Task<GetNamespaceResponse?> HandleAsync(GetNamespaceQuery query, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(query.NamespaceName, "jobNamespace");

        return session.QuerySingleAsync(
            "GetNamespace",
            cmd => cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, name),
            DbProjectionResolver.Resolve<GetNamespaceResponse>(),
            ct
        );
    }
}

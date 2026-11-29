namespace Acta;

/// <summary>
/// One catalog contribution to typed-enqueue routing: a namespace and the manifests whose descriptors
/// are visible there. Produced by <c>IActaBuilder.Reference</c>, by every worker registration, and by the EF Core
/// package's <c>IActaOutboxBuilder.Reference</c>.
/// </summary>
internal sealed record CatalogDeclaration(string NamespaceName, IReadOnlyList<ManifestRegistration> Manifests)
{
    /// <summary>Adds <typeparamref name="TManifest"/> under <paramref name="jobNamespace"/> to <paramref name="references"/> once.</summary>
    public static void Reference<TManifest>(List<CatalogDeclaration> references, string jobNamespace)
        where TManifest : class, IJobManifest
    {
        jobNamespace = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace), reserveSystem: true);

        if (
            !references.Any(r =>
                string.Equals(r.NamespaceName, jobNamespace, StringComparison.Ordinal) && r.Manifests[0].ManifestType == typeof(TManifest)
            )
        )
        {
            references.Add(
                new CatalogDeclaration(jobNamespace, [new ManifestRegistration(typeof(TManifest), static () => TManifest.Descriptors)])
            );
        }
    }
}

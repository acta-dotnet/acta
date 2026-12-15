namespace Acta;

/// <summary>
/// What a programmatic catalog deploy or migration did in one registered worker namespace: the version and environment it
/// ran as, the definitions it added, changed, and left unchanged alongside any stored active definitions this build no
/// longer declares and any permanent jobs left paused, or, when <see cref="IsOlder"/> is true, the newer
/// <see cref="CurrentDeploymentVersion"/> the namespace stayed at without writing.
/// </summary>
public sealed record ActaNamespaceDeployment(
    string NamespaceName,
    string DeploymentVersion,
    string? EnvironmentName,
    string? CurrentDeploymentVersion,
    bool IsOlder,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Changed,
    int Unchanged,
    IReadOnlyList<string> Undeclared,
    IReadOnlyList<string> Paused
)
{
    internal static ActaNamespaceDeployment From(NamespaceDeployment d) =>
        new(
            d.NamespaceName,
            d.DeploymentVersion,
            d.EnvironmentName,
            d.CurrentDeploymentVersion,
            d.IsOlder,
            d.Added,
            d.Changed,
            d.Unchanged,
            d.Undeclared,
            d.Paused
        );
}

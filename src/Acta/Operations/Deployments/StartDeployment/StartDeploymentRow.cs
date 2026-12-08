namespace Acta;

/// <summary>
/// One namespace of a deploy: its id, the version it currently stands at (null when no deploy has landed), and whether
/// the deploying version has landed there before.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class StartDeploymentRow
{
    public readonly string NamespaceName;
    public readonly int NamespaceId;
    public readonly string? CurrentDeploymentVersion;
    public readonly bool IsDeployed;

    public StartDeploymentRow(string NamespaceName, int NamespaceId, string? CurrentDeploymentVersion, bool IsDeployed)
    {
        this.NamespaceName = NamespaceName;
        this.NamespaceId = NamespaceId;
        this.CurrentDeploymentVersion = CurrentDeploymentVersion;
        this.IsDeployed = IsDeployed;
    }
}

using System.Data.Common;

namespace Acta;

/// <summary>The namespaces a deploy is about to write and the version deploying, in the deploy's own transaction.</summary>
internal sealed class StartDeploymentCommand
{
    public readonly DbTransaction Transaction;
    public readonly IReadOnlyList<string> NamespaceNames;
    public readonly string DeploymentVersion;

    public StartDeploymentCommand(DbTransaction Transaction, IReadOnlyList<string> NamespaceNames, string DeploymentVersion)
    {
        this.Transaction = Transaction;
        this.NamespaceNames = NamespaceNames;
        this.DeploymentVersion = DeploymentVersion;
    }
}

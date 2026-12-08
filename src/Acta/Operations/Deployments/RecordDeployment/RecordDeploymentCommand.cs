using System.Data.Common;

namespace Acta;

/// <summary>
/// The version a deploy landed in a namespace, with the namespace's declared owner and description and what the
/// <c>namespace.deployed</c> event says of it: the version it replaced, whether the deploy was forced, the jobs it
/// added and changed, and <see cref="NameChanges"/>, a person's summary of the durable names it changed. A null
/// version records nothing and writes the owner and description alone: what a start under <c>MigrateOnStartup</c> leaves.
/// </summary>
internal sealed class RecordDeploymentCommand
{
    public readonly DbTransaction Transaction;
    public readonly int NamespaceId;
    public readonly string? DeploymentVersion;
    public readonly string? OwnerTeam;
    public readonly string? Description;
    public readonly string? PreviousDeploymentVersion;
    public readonly bool Forced;
    public readonly IReadOnlyList<string> Added;
    public readonly IReadOnlyList<string> Changed;
    public readonly string? NameChanges;

    public RecordDeploymentCommand(
        DbTransaction Transaction,
        int NamespaceId,
        string? DeploymentVersion,
        string? OwnerTeam,
        string? Description,
        string? PreviousDeploymentVersion,
        bool Forced,
        IReadOnlyList<string> Added,
        IReadOnlyList<string> Changed,
        string? NameChanges = null
    )
    {
        this.Transaction = Transaction;
        this.NamespaceId = NamespaceId;
        this.DeploymentVersion = DeploymentVersion;
        this.OwnerTeam = OwnerTeam;
        this.Description = Description;
        this.PreviousDeploymentVersion = PreviousDeploymentVersion;
        this.Forced = Forced;
        this.Added = Added;
        this.Changed = Changed;
        this.NameChanges = NameChanges;
    }
}

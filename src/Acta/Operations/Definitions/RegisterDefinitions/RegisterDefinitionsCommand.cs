using System.Collections.Immutable;
using System.Data.Common;

namespace Acta;

/// <summary>
/// A namespace's whole definitions set, with the catalog as the caller read it; written through
/// <see cref="Transaction"/> when a deploy owns one. <see cref="DeploymentVersion"/> is the app version
/// deploying, kept on each definition this call inserts. <see cref="Retention"/> is <c>JobsOptions.Retention</c>,
/// the retention of each descriptor that states none.
/// </summary>
internal sealed class RegisterDefinitionsCommand
{
    public readonly int NamespaceId;
    public readonly ImmutableArray<JobDescriptor> Descriptors;
    public readonly IReadOnlyList<StoredDefinitionContract> Stored;
    public readonly string DeploymentVersion;
    public readonly TimeSpan Retention;
    public readonly DbTransaction? Transaction;

    public RegisterDefinitionsCommand(
        int NamespaceId,
        ImmutableArray<JobDescriptor> Descriptors,
        IReadOnlyList<StoredDefinitionContract> Stored,
        string DeploymentVersion,
        TimeSpan Retention,
        DbTransaction? Transaction = null
    )
    {
        this.NamespaceId = NamespaceId;
        this.Descriptors = Descriptors;
        this.Stored = Stored;
        this.DeploymentVersion = DeploymentVersion;
        this.Retention = Retention;
        this.Transaction = Transaction;
    }
}

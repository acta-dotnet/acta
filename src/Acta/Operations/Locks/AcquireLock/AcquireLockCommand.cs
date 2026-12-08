namespace Acta;

/// <summary>One lock in a namespace to take for a job, held for the time to live unless extended.</summary>
internal sealed class AcquireLockCommand
{
    public readonly int NamespaceId;
    public readonly string Key;
    public readonly TimeSpan Ttl;
    public readonly long OwnerJobId;
    public readonly ExecutionFence? Fence;

    public AcquireLockCommand(int NamespaceId, string Key, TimeSpan Ttl, long OwnerJobId, ExecutionFence? Fence = null)
    {
        this.NamespaceId = NamespaceId;
        this.Key = Key;
        this.Ttl = Ttl;
        this.OwnerJobId = OwnerJobId;
        this.Fence = Fence;
    }
}

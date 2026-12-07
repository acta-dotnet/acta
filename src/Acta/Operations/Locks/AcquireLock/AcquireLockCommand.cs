namespace Acta;

/// <summary>One lock in a namespace to take for a job, held for the time to live unless extended.</summary>
internal sealed record AcquireLockCommand(int NamespaceId, string Key, TimeSpan Ttl, long OwnerJobId, ExecutionFence? Fence = null);

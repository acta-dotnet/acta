namespace Acta;

/// <summary>One slot to take for a job among the first <c>Limit</c> slots of a concurrency key in a namespace.</summary>
internal sealed class AcquireLockSlotCommand
{
    public readonly int NamespaceId;
    public readonly string Key;
    public readonly int Limit;
    public readonly TimeSpan Ttl;
    public readonly long OwnerJobId;

    public AcquireLockSlotCommand(int NamespaceId, string Key, int Limit, TimeSpan Ttl, long OwnerJobId)
    {
        this.NamespaceId = NamespaceId;
        this.Key = Key;
        this.Limit = Limit;
        this.Ttl = Ttl;
        this.OwnerJobId = OwnerJobId;
    }
}

namespace Acta;

/// <summary>One slot to take for a job among the first <c>Limit</c> slots of a concurrency key in a namespace.</summary>
internal sealed record AcquireLockSlotCommand(int NamespaceId, string Key, int Limit, TimeSpan Ttl, long OwnerJobId);

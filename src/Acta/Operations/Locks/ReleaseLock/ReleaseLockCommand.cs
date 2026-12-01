namespace Acta;

/// <summary>One held lock in a namespace to give back.</summary>
internal sealed record ReleaseLockCommand(int NamespaceId, LockToken Token);

namespace Acta;

/// <summary>One held lock in a namespace to give back.</summary>
internal sealed class ReleaseLockCommand
{
    public readonly int NamespaceId;
    public readonly LockToken Token;

    public ReleaseLockCommand(int NamespaceId, LockToken Token)
    {
        this.NamespaceId = NamespaceId;
        this.Token = Token;
    }
}

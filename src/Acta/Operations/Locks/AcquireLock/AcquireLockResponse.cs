namespace Acta;

/// <summary>The hold taken, carried to extend and release; null when the lock is held.</summary>
internal readonly struct AcquireLockResponse
{
    public readonly LockToken? Token;

    public AcquireLockResponse(LockToken? Token)
    {
        this.Token = Token;
    }
}

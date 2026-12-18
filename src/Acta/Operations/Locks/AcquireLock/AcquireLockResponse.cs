namespace Acta;

/// <summary>
/// The hold taken, carried to extend and release, with its fencing token, the ledger's count of locks taken; the hold is
/// null when the lock is held.
/// </summary>
internal readonly struct AcquireLockResponse
{
    public readonly LockToken? Token;
    public readonly long FencingToken;

    public AcquireLockResponse(LockToken? Token, long FencingToken)
    {
        this.Token = Token;
        this.FencingToken = FencingToken;
    }
}

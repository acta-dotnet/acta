namespace Acta;

/// <summary>
/// The hold taken, carried to extend and release, with the database time it was taken in microseconds since 1970; the hold
/// is null when the lock is held.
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

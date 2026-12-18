namespace Acta;

/// <summary>The lock an action runs under, handed to it by <c>ctx.RunWithLockAsync(key, held => ...)</c>.</summary>
public readonly record struct LockContext
{
    internal LockContext(long fencingToken) => FencingToken = fencingToken;

    /// <summary>
    /// A number that grows from one holder of the lock to the next. A lock cannot stop a write that was already on its way
    /// when the lease ran out, so keep the number in the row the action writes and write only
    /// <c>WHERE fence &lt;= @token</c>: a late write then changes nothing. It is a count the ledger keeps of the locks
    /// taken, with no clock in it: a later holder's number is larger, and numbers are skipped. Use it only inside the
    /// action it was handed to.
    /// </summary>
    public long FencingToken { get; }
}

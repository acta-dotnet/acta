namespace Acta;

/// <summary>
/// A bounded claim request: expired-lease recovery plus a due-Pending claim of at most
/// <see cref="BatchSize"/> rows, stamping <see cref="ClaimToken"/> valid for
/// <see cref="LeaseTtlSeconds"/> from the source-database clock.
/// </summary>
internal sealed class ClaimOutboxCommand
{
    public readonly Guid ClaimToken;
    public readonly int BatchSize;
    public readonly int LeaseTtlSeconds;

    public ClaimOutboxCommand(Guid ClaimToken, int BatchSize, int LeaseTtlSeconds)
    {
        this.ClaimToken = ClaimToken;
        this.BatchSize = BatchSize;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
    }
}

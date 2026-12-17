namespace Acta;

/// <summary>Whether the worker still leased the row at that execution, so its lease moved.</summary>
internal readonly struct ExtendJobLeaseResponse
{
    public readonly bool Renewed;

    public ExtendJobLeaseResponse(bool Renewed)
    {
        this.Renewed = Renewed;
    }
}

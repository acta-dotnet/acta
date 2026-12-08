namespace Acta;

/// <summary>Whether the hold was given back; false when its token no longer matches.</summary>
internal readonly struct ReleaseLockResponse
{
    public readonly bool Released;

    public ReleaseLockResponse(bool Released)
    {
        this.Released = Released;
    }
}

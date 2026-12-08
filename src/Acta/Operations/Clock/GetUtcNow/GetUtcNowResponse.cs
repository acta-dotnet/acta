namespace Acta;

/// <summary>The database server's clock, as UTC.</summary>
internal sealed class GetUtcNowResponse
{
    public readonly DateTime UtcNow;

    public GetUtcNowResponse(DateTime UtcNow)
    {
        this.UtcNow = UtcNow;
    }
}

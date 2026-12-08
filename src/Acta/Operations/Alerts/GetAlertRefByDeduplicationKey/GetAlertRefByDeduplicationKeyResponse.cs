namespace Acta;

/// <summary>The ref of the open alert holding the deduplication key.</summary>
internal sealed class GetAlertRefByDeduplicationKeyResponse
{
    public readonly AlertRef AlertRef;

    public GetAlertRefByDeduplicationKeyResponse(AlertRef AlertRef)
    {
        this.AlertRef = AlertRef;
    }
}

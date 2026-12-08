namespace Acta;

/// <summary>The alert to read, by its public ref.</summary>
internal sealed class GetAlertQuery
{
    public readonly AlertRef AlertRef;

    public GetAlertQuery(AlertRef AlertRef)
    {
        this.AlertRef = AlertRef;
    }
}

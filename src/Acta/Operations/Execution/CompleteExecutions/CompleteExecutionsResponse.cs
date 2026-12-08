namespace Acta;

/// <summary>One answer per completion of the batch.</summary>
internal sealed class CompleteExecutionsResponse
{
    public readonly IReadOnlyList<CompleteExecutionsRow> Rows;

    public CompleteExecutionsResponse(IReadOnlyList<CompleteExecutionsRow> Rows)
    {
        this.Rows = Rows;
    }
}

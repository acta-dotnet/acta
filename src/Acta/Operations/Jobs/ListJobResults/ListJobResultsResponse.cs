namespace Acta;

/// <summary>The results the executions asked for stored; one the read does not answer is absent.</summary>
internal sealed class ListJobResultsResponse
{
    public IReadOnlyList<ListJobResultsItem> Results { get; init; }

    public ListJobResultsResponse(IReadOnlyList<ListJobResultsItem> Results)
    {
        this.Results = Results;
    }
}

namespace Acta;

/// <summary>The executions to read the results of, each a job and the execution number that stored it.</summary>
internal sealed class ListJobResultsQuery
{
    public readonly IReadOnlyList<(long JobId, long ExecutionNumber)> Executions;

    public ListJobResultsQuery(IReadOnlyList<(long JobId, long ExecutionNumber)> Executions)
    {
        this.Executions = Executions;
    }
}

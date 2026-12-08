namespace Acta;

/// <summary>The worker to read, by its public ref.</summary>
internal sealed class GetWorkerQuery
{
    public readonly WorkerRef WorkerRef;

    public GetWorkerQuery(WorkerRef WorkerRef)
    {
        this.WorkerRef = WorkerRef;
    }
}

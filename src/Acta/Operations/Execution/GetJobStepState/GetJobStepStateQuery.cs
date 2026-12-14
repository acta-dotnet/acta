namespace Acta;

/// <summary>The executing attempt whose job's step state to read.</summary>
internal sealed class GetJobStepStateQuery
{
    public readonly ExecutionFence Fence;

    public GetJobStepStateQuery(ExecutionFence Fence)
    {
        this.Fence = Fence;
    }
}

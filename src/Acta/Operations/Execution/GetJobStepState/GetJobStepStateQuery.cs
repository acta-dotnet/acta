namespace Acta;

/// <summary>The executing attempt whose job's step state to read, and the bytes of step results the read may keep.</summary>
internal sealed class GetJobStepStateQuery
{
    public readonly ExecutionFence Fence;
    public readonly long MaxResultBytes;

    public GetJobStepStateQuery(ExecutionFence Fence, long MaxResultBytes)
    {
        this.Fence = Fence;
        this.MaxResultBytes = MaxResultBytes;
    }
}

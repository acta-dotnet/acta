namespace Acta;

/// <summary>The executing attempt whose succeeded steps to preload on a replay.</summary>
internal sealed class ListSucceededJobStepsQuery
{
    public readonly ExecutionFence Fence;

    public ListSucceededJobStepsQuery(ExecutionFence Fence)
    {
        this.Fence = Fence;
    }
}

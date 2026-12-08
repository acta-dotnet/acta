namespace Acta;

/// <summary>The attempt asking for its firing's envelope, identified by its execution fence.</summary>
internal sealed class GetScheduleFiringQuery
{
    public readonly ExecutionFence Fence;

    public GetScheduleFiringQuery(ExecutionFence Fence)
    {
        this.Fence = Fence;
    }
}

namespace Acta;

/// <summary>The attempt whose job's durable step and checkpoint state to clear, under that attempt's fence.</summary>
internal sealed class ResetJobStateCommand
{
    public readonly ExecutionFence Fence;

    public ResetJobStateCommand(ExecutionFence Fence)
    {
        this.Fence = Fence;
    }
}

namespace Acta;

/// <summary>The step to read or open under the attempt's fence, and whether it runs at most once.</summary>
internal sealed class StartJobStepCommand
{
    public readonly ExecutionFence Fence;
    public readonly string Name;
    public readonly bool AtMostOnce;

    public StartJobStepCommand(ExecutionFence Fence, string Name, bool AtMostOnce)
    {
        this.Fence = Fence;
        this.Name = Name;
        this.AtMostOnce = AtMostOnce;
    }
}

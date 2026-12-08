namespace Acta;

/// <summary>The alert an operator or running handler resolves, with their note, actor, and optional execution fence.</summary>
internal sealed class ResolveAlertCommand
{
    public readonly AlertRef AlertRef;
    public readonly string? ReasonMessage;
    public readonly string? Actor;
    public readonly ExecutionFence? Fence;

    public ResolveAlertCommand(AlertRef AlertRef, string? ReasonMessage, string? Actor, ExecutionFence? Fence = null)
    {
        this.AlertRef = AlertRef;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
        this.Fence = Fence;
    }
}

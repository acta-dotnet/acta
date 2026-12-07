namespace Acta;

/// <summary>The alert an operator or running handler resolves, with their note, actor, and optional execution fence.</summary>
internal sealed record ResolveAlertCommand(AlertRef AlertRef, string? ReasonMessage, string? Actor, ExecutionFence? Fence = null);

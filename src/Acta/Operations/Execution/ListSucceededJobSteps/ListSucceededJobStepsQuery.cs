namespace Acta;

/// <summary>The executing attempt whose succeeded steps to preload on a replay.</summary>
internal sealed record ListSucceededJobStepsQuery(ExecutionFence Fence);

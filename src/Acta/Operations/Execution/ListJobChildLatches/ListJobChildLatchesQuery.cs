namespace Acta;

/// <summary>The executing parent attempt whose settled child-outcome latches to preload before joining a child group.</summary>
internal sealed record ListJobChildLatchesQuery(ExecutionFence Fence);

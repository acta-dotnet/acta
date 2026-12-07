namespace Acta;

/// <summary>The executing parent attempt and specific child latch names to preload before joining a child group.</summary>
internal sealed record ListJobChildLatchesQuery(ExecutionFence Fence, IReadOnlyList<string> Names);

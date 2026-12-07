namespace Acta;

/// <summary>One settled child-outcome latch row, in SELECT order.</summary>
internal sealed record ListJobChildLatchesItem(string CheckpointName, byte ValueFormatId, byte[]? Value);

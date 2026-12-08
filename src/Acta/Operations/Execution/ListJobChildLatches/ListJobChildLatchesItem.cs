namespace Acta;

/// <summary>One settled child-outcome latch row, in SELECT order.</summary>
internal sealed class ListJobChildLatchesItem
{
    public readonly string CheckpointName;
    public readonly byte ValueFormatId;
    public readonly byte[]? Value;

    public ListJobChildLatchesItem(string CheckpointName, byte ValueFormatId, byte[]? Value)
    {
        this.CheckpointName = CheckpointName;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
    }
}

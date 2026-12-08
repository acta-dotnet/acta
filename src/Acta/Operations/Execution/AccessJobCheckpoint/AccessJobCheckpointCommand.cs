namespace Acta;

/// <summary>
/// One validated <c>access_job_checkpoint</c> call; a write action carries the payload columns. Every action binds the fence,
/// and the write actions check it.
/// </summary>
internal sealed class AccessJobCheckpointCommand
{
    public readonly AccessJobCheckpointAction Action;
    public readonly ExecutionFence Fence;
    public readonly CheckpointKindCode Kind;
    public readonly string Name;
    public readonly byte ValueFormatId;
    public readonly byte[]? Value;

    public AccessJobCheckpointCommand(
        AccessJobCheckpointAction Action,
        ExecutionFence Fence,
        CheckpointKindCode Kind,
        string Name,
        byte ValueFormatId,
        byte[]? Value
    )
    {
        this.Action = Action;
        this.Fence = Fence;
        this.Kind = Kind;
        this.Name = Name;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
    }
}

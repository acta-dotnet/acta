namespace Acta;

/// <summary>
/// One operator command to park on the slot's signal checkpoint: inserted when the checkpoint is free, superseding
/// a pending command older than <see cref="StaleBeforeUtc"/> (the worker-dead window, so nothing live
/// races the overwrite) whose value is still <see cref="ReplaceableValue"/>, rejected otherwise. Consume
/// matches the stored value, so an overwrite is never consumed as the command it replaced.
/// </summary>
internal sealed class ParkOutboxSignalCommand
{
    public readonly long JobId;
    public readonly string Name;
    public readonly byte ValueFormatId;
    public readonly byte[] Value;
    public readonly DateTime StaleBeforeUtc;
    public readonly byte[]? ReplaceableValue;

    public ParkOutboxSignalCommand(
        long JobId,
        string Name,
        byte ValueFormatId,
        byte[] Value,
        DateTime StaleBeforeUtc,
        byte[]? ReplaceableValue
    )
    {
        this.JobId = JobId;
        this.Name = Name;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
        this.StaleBeforeUtc = StaleBeforeUtc;
        this.ReplaceableValue = ReplaceableValue;
    }
}

namespace Acta;

/// <summary>
/// One durable checkpoint of a job: a user variable, signal, sleep timer, progress, or child's outcome, told apart by its
/// kind. Its value is stated by format and size and read by <see cref="IJobs.GetCheckpointValueAsync"/>. User checkpoints
/// are named in dotted kebab, system ones <c>sys.*</c>.
/// </summary>
public sealed class ListJobCheckpointsItem
{
    /// <summary>The checkpoint's kind: variable, signal, timer, progress, or child.</summary>
    public CheckpointKindCode Kind { get; init; }

    /// <summary>The checkpoint's name, unique within its job and kind.</summary>
    public string Name { get; init; }

    /// <summary>Pending, set, or expired for a signal or a child, pending or consumed for a timer; null for a kind that has none, such as a variable.</summary>
    public CheckpointStatusCode? Status { get; init; }

    /// <summary>When a bounded wait expires or a timer is due, in UTC; null otherwise.</summary>
    public DateTime? DueAtUtc { get; init; }

    /// <summary>The id of the format the checkpoint's value is stored in: 1 for JSON, 2 for bytes, 128 to 255 for an application's own; 0 when it holds no value.</summary>
    public byte ValueFormatId { get; init; }

    /// <summary>The stored value's size in bytes; null when it holds none. The value itself is read from /jobs/{jobRef}/checkpoints/{checkpointKind}/{checkpointName}/value.</summary>
    public long? ValueByteLength { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC; any write moves it.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The number of the job's execution that wrote the checkpoint as it stands; null when its last write came from outside the job's executions, such as a raised signal, a child's outcome, or an operator's restart.</summary>
    public long? ExecutionNumber { get; init; }

    public ListJobCheckpointsItem(
        CheckpointKindCode Kind,
        string Name,
        CheckpointStatusCode? Status,
        DateTime? DueAtUtc,
        byte ValueFormatId,
        long? ValueByteLength,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long? ExecutionNumber
    )
    {
        this.Kind = Kind;
        this.Name = Name;
        this.Status = Status;
        this.DueAtUtc = DueAtUtc;
        this.ValueFormatId = ValueFormatId;
        this.ValueByteLength = ValueByteLength;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.ExecutionNumber = ExecutionNumber;
    }
}

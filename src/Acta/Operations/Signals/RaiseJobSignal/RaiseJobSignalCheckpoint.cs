namespace Acta;

/// <summary>
/// One raise as the SQL takes it, the caller having validated the name and payload: the resolved job,
/// the checkpoint's kind and name, the payload, and the audit input. A child latch also names the child and the
/// status it reports, so the raise writes nothing once the child holds another.
/// </summary>
internal sealed class RaiseJobSignalCheckpoint
{
    public readonly long JobId;
    public readonly CheckpointKindCode Kind;
    public readonly string Name;
    public readonly byte ValueFormatId;
    public readonly byte[]? Value;
    public readonly JobControlInput Input;
    public readonly Guid? ChildJobRef;
    public readonly JobStatusCode? ChildStatus;

    public RaiseJobSignalCheckpoint(
        long JobId,
        CheckpointKindCode Kind,
        string Name,
        byte ValueFormatId,
        byte[]? Value,
        JobControlInput Input,
        Guid? ChildJobRef = null,
        JobStatusCode? ChildStatus = null
    )
    {
        this.JobId = JobId;
        this.Kind = Kind;
        this.Name = Name;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
        this.Input = Input;
        this.ChildJobRef = ChildJobRef;
        this.ChildStatus = ChildStatus;
    }
}

namespace Acta;

/// <summary>One note under the attempt and the worker that wrote it, with an optional detail payload.</summary>
internal sealed class RecordJobNoteCommand
{
    public readonly ExecutionFence Fence;
    public readonly string Message;
    public readonly JobPayload? Detail;

    public RecordJobNoteCommand(ExecutionFence Fence, string Message, JobPayload? Detail)
    {
        this.Fence = Fence;
        this.Message = Message;
        this.Detail = Detail;
    }
}

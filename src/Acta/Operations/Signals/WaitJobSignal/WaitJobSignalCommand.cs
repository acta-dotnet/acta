namespace Acta;

/// <summary>
/// The checkpoint an attempt waits on under its fence, and the wait's bound: a length in database-clock seconds or an absolute
/// instant, at most one of them (neither is unbounded).
/// </summary>
internal sealed class WaitJobSignalCommand
{
    public readonly ExecutionFence Fence;
    public readonly CheckpointKindCode Kind;
    public readonly string Name;
    public readonly int? TimeoutSeconds;
    public readonly DateTime? DueAtUtc;

    public WaitJobSignalCommand(ExecutionFence Fence, CheckpointKindCode Kind, string Name, int? TimeoutSeconds, DateTime? DueAtUtc)
    {
        this.Fence = Fence;
        this.Kind = Kind;
        this.Name = Name;
        this.TimeoutSeconds = TimeoutSeconds;
        this.DueAtUtc = DueAtUtc;
    }
}

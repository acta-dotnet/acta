namespace Acta;

/// <summary>A batch of completions by one worker, of every shape, written in one transaction.</summary>
internal sealed class CompleteExecutionsCommand
{
    public readonly int WorkerId;
    public readonly IReadOnlyList<CompleteExecutionsValues> Completions;

    /// <summary>Every completion is plain (<see cref="CompleteExecutionsValues.IsPlain"/>), so the routine takes its plain path.</summary>
    public readonly bool IsPlain;

    public CompleteExecutionsCommand(int WorkerId, IReadOnlyList<CompleteExecutionsValues> Completions)
    {
        this.WorkerId = WorkerId;
        this.Completions = Completions;
        IsPlain = Completions.All(static c => c.IsPlain);
    }
}

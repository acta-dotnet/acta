namespace Acta;

/// <summary>A batch of completions by one worker, of every shape, written in one transaction.</summary>
internal sealed class CompleteExecutionsCommand
{
    public readonly int WorkerId;
    public readonly IReadOnlyList<CompleteExecutionsValues> Completions;

    public CompleteExecutionsCommand(int WorkerId, IReadOnlyList<CompleteExecutionsValues> Completions)
    {
        this.WorkerId = WorkerId;
        this.Completions = Completions;
    }
}

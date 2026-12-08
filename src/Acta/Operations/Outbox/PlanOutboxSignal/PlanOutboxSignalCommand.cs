namespace Acta;

/// <summary>The command row the tick read, matched by its stored value, and the plan to store in its place.</summary>
internal sealed class PlanOutboxSignalCommand
{
    public readonly long JobId;
    public readonly string Name;
    public readonly byte[] Value;
    public readonly byte[] PlannedValue;

    public PlanOutboxSignalCommand(long JobId, string Name, byte[] Value, byte[] PlannedValue)
    {
        this.JobId = JobId;
        this.Name = Name;
        this.Value = Value;
        this.PlannedValue = PlannedValue;
    }
}

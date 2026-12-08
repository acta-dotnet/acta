namespace Acta;

/// <summary>Whether the plan was stored; false when the command read is no longer the one stored.</summary>
internal readonly struct PlanOutboxSignalResponse
{
    public readonly bool Planned;

    public PlanOutboxSignalResponse(bool Planned)
    {
        this.Planned = Planned;
    }
}

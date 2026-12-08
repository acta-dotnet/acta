namespace Acta;

/// <summary>
/// Definition/slot id pair returned by <c>register_schedules</c>.
/// </summary>
[DbProjection]
internal readonly struct RegisterSchedulesRow
{
    public readonly int DefinitionId;
    public readonly long SlotId;

    public RegisterSchedulesRow(int DefinitionId, long SlotId)
    {
        this.DefinitionId = DefinitionId;
        this.SlotId = SlotId;
    }
}

namespace Acta;

/// <summary>
/// All schedules for one definition, grouped for a single <c>RegisterSchedules</c> call: the slot's serialized
/// default input, the delivery that decides whether a slot exists, and each schedule as the registration plan
/// computed it.
/// </summary>
internal sealed class DefinitionSchedules
{
    public readonly int NamespaceId;
    public readonly int DefinitionId;
    public readonly byte InputFormatId;
    public readonly ReadOnlyMemory<byte> Input;
    public readonly ScheduledDeliveryCode ScheduledDelivery;
    public readonly IReadOnlyList<SlotSchedule> Schedules;

    public DefinitionSchedules(
        int NamespaceId,
        int DefinitionId,
        byte InputFormatId,
        ReadOnlyMemory<byte> Input,
        ScheduledDeliveryCode ScheduledDelivery,
        IReadOnlyList<SlotSchedule> Schedules
    )
    {
        this.NamespaceId = NamespaceId;
        this.DefinitionId = DefinitionId;
        this.InputFormatId = InputFormatId;
        this.Input = Input;
        this.ScheduledDelivery = ScheduledDelivery;
        this.Schedules = Schedules;
    }
}

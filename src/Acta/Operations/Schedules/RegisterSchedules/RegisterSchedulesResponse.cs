namespace Acta;

/// <summary>The recurring slot of every definition registered, one per definition.</summary>
internal readonly struct RegisterSchedulesResponse
{
    public readonly IReadOnlyList<RegisterSchedulesRow> Slots;

    public RegisterSchedulesResponse(IReadOnlyList<RegisterSchedulesRow> Slots)
    {
        this.Slots = Slots;
    }
}

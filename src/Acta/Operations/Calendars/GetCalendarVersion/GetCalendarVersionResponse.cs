namespace Acta;

/// <summary>One version of a family: its role, its status, and its definition.</summary>
internal sealed class GetCalendarVersionResponse
{
    public readonly CalendarRole Role;
    public readonly CalendarStatus Status;
    public readonly ReadOnlyMemory<byte> Definition;

    public GetCalendarVersionResponse(CalendarRole Role, CalendarStatus Status, ReadOnlyMemory<byte> Definition)
    {
        this.Role = Role;
        this.Status = Status;
        this.Definition = Definition;
    }
}

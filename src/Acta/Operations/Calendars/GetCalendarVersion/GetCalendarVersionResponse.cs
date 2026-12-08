namespace Acta;

/// <summary>One version of a family: its role, its status, and its definition.</summary>
internal sealed class GetCalendarVersionResponse
{
    public readonly CalendarRoleCode Role;
    public readonly CalendarStatusCode Status;
    public readonly ReadOnlyMemory<byte> Definition;

    public GetCalendarVersionResponse(CalendarRoleCode Role, CalendarStatusCode Status, ReadOnlyMemory<byte> Definition)
    {
        this.Role = Role;
        this.Status = Status;
        this.Definition = Definition;
    }
}

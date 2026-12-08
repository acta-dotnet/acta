namespace Acta;

/// <summary>
/// A compiled catalog definition: its kind and role, the canonical JSON the content hash is taken over, and the
/// calendar it compiles to, one of the two by role.
/// </summary>
internal sealed class CompiledCalendar
{
    public readonly string Kind;
    public readonly CalendarRoleCode Role;
    public readonly ReadOnlyMemory<byte> CanonicalJson;
    public readonly string ContentHash;
    public readonly IActaCalendar? Calendar;
    public readonly IActaAvailabilityCalendar? Availability;

    public CompiledCalendar(
        string Kind,
        CalendarRoleCode Role,
        ReadOnlyMemory<byte> CanonicalJson,
        string ContentHash,
        IActaCalendar? Calendar,
        IActaAvailabilityCalendar? Availability
    )
    {
        this.Kind = Kind;
        this.Role = Role;
        this.CanonicalJson = CanonicalJson;
        this.ContentHash = ContentHash;
        this.Calendar = Calendar;
        this.Availability = Availability;
    }
}

namespace Acta;

/// <summary>One version of a family with its definition, as a publication or a preview reads it, and the namespace the family lives in.</summary>
[DbProjection(ByName = true)]
internal sealed class FamilyVersion
{
    public readonly int NamespaceId;
    public readonly int Version;
    public readonly CalendarRoleCode Role;
    public readonly CalendarStatusCode Status;
    public readonly ReadOnlyMemory<byte> Definition;

    public FamilyVersion(int NamespaceId, int Version, CalendarRoleCode Role, CalendarStatusCode Status, ReadOnlyMemory<byte> Definition)
    {
        this.NamespaceId = NamespaceId;
        this.Version = Version;
        this.Role = Role;
        this.Status = Status;
        this.Definition = Definition;
    }
}

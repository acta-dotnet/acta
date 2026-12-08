namespace Acta;

/// <summary>
/// What a publication or a preview reads of a family: its Published version and the version asked for, each null when
/// the family has none. Both are one row when the version asked for is the Published one.
/// </summary>
internal sealed class GetCalendarPublicationResponse
{
    public readonly FamilyVersion? Current;
    public readonly FamilyVersion? Candidate;

    public GetCalendarPublicationResponse(FamilyVersion? Current, FamilyVersion? Candidate)
    {
        this.Current = Current;
        this.Candidate = Candidate;
    }
}

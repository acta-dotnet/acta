namespace Acta;

/// <summary>Which groups of the plan applied; the admitter replans the stale rest.</summary>
internal sealed class AdmitScheduleFiringsResponse
{
    public readonly IReadOnlyList<AdmitScheduleFiringsRow> Groups;

    public AdmitScheduleFiringsResponse(IReadOnlyList<AdmitScheduleFiringsRow> Groups)
    {
        this.Groups = Groups;
    }
}

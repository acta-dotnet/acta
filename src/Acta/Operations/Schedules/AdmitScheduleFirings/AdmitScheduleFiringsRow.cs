namespace Acta;

/// <summary>One group of the applied plan, by its ordinal: whether it applied, or was stale and replans.</summary>
[DbProjection(ByName = true)]
internal sealed class AdmitScheduleFiringsRow
{
    public readonly int Ordinal;
    public readonly bool Applied;

    public AdmitScheduleFiringsRow(int Ordinal, bool Applied)
    {
        this.Ordinal = Ordinal;
        this.Applied = Applied;
    }
}

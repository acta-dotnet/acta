namespace Acta;

/// <summary>The wait decision plus the stored payload when the outcome is ContinueSet.</summary>
[DbProjection]
internal sealed class WaitJobSignalResponse
{
    public readonly WaitJobSignalOutcomeCode Outcome;
    public readonly byte ValueFormatId;
    public readonly byte[]? Value;

    public WaitJobSignalResponse(WaitJobSignalOutcomeCode Outcome, byte ValueFormatId, byte[]? Value)
    {
        this.Outcome = Outcome;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
    }
}

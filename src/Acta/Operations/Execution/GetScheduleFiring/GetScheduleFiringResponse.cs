namespace Acta;

/// <summary>The envelope of the firing the attempt holds, and whether the attempt is the firing's first.</summary>
internal sealed class GetScheduleFiringResponse
{
    public readonly FiringEnvelope Firing;
    public readonly bool FirstAttempt;

    public GetScheduleFiringResponse(FiringEnvelope Firing, bool FirstAttempt)
    {
        this.Firing = Firing;
        this.FirstAttempt = FirstAttempt;
    }
}

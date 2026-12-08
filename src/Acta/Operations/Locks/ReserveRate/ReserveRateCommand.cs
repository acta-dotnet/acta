namespace Acta;

/// <summary>One turn to spend for a job from the rate meter of a rate name in a namespace.</summary>
internal sealed class ReserveRateCommand
{
    public readonly int NamespaceId;
    public readonly string RateName;
    public readonly long JobId;
    public readonly int IntervalMilliseconds;
    public readonly int Burst;
    public readonly int GraceSeconds;

    public ReserveRateCommand(int NamespaceId, string RateName, long JobId, int IntervalMilliseconds, int Burst, int GraceSeconds)
    {
        this.NamespaceId = NamespaceId;
        this.RateName = RateName;
        this.JobId = JobId;
        this.IntervalMilliseconds = IntervalMilliseconds;
        this.Burst = Burst;
        this.GraceSeconds = GraceSeconds;
    }
}

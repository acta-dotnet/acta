namespace Acta;

/// <summary>
/// One rate-meter answer, on the store's clock. <see cref="ResumeAtUtc"/> is the instant this job's turn comes
/// when <see cref="Admitted"/> is false, and the instant the start was taken when it is true.
/// <see cref="WaitMilliseconds"/> is the turn minus the store's clock, zero when admitted, so a caller that
/// sleeps it out never imports host skew.
/// </summary>
internal readonly struct ReserveRateResponse
{
    public readonly bool Admitted;
    public readonly DateTime ResumeAtUtc;
    public readonly long WaitMilliseconds;

    public ReserveRateResponse(bool Admitted, DateTime ResumeAtUtc, long WaitMilliseconds)
    {
        this.Admitted = Admitted;
        this.ResumeAtUtc = ResumeAtUtc;
        this.WaitMilliseconds = WaitMilliseconds;
    }
}

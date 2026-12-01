namespace Acta;

/// <summary>
/// One rate-meter answer, on the store's clock. <paramref name="ResumeAtUtc"/> is the instant this job's turn comes
/// when <paramref name="Admitted"/> is false, and the instant the start was taken when it is true.
/// <paramref name="WaitMilliseconds"/> is the turn minus the store's clock, zero when admitted, so a caller that
/// sleeps it out never imports host skew.
/// </summary>
internal readonly record struct ReserveRateResponse(bool Admitted, DateTime ResumeAtUtc, long WaitMilliseconds);

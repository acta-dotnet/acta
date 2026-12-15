namespace Acta.Verify;

public static class Verdicts
{
    public static string Overall(IEnumerable<CaseResult> results, bool aborted, bool settingsVerified)
    {
        var cases = results.ToArray();
        if (cases.Any(c => c.Status == "FAIL"))
        {
            return "FAIL";
        }
        if (aborted)
        {
            return "ABORTED";
        }
        return settingsVerified && cases.Length > 0 && cases.All(c => c.Status is "PASS" or "NOT_APPLICABLE") ? "PASS" : "INCONCLUSIVE";
    }

    /// <summary>
    /// What a measured trial says about its rate: held when its jobs reconciled and its measurement qualified; missed when
    /// the machine did not keep up with it, whether in the engine or in the harness that shares it; a harness error when
    /// the window measured nothing.
    /// </summary>
    public static string RateOutcome(CaseResult trial) =>
        trial.Status == "FAIL" ? "failed"
        : trial.Status != "PASS" || trial.Measurement is "UNAVAILABLE" or "NOT_MEASURED" ? "harness error"
        : trial.Measurement == "VALID" ? "held"
        : "missed";

    public static int ExitCode(string status, bool harnessError = false) =>
        status switch
        {
            "FAIL" => 1,
            "ABORTED" => 130,
            _ when harnessError => 3,
            "PASS" => 0,
            _ => 2,
        };

    public static string Measurement(
        long intended,
        long missed,
        bool observerLost,
        double p99Ms,
        double sloMs,
        double backlogSlope,
        double slopeTolerance,
        double maxMissedFraction
    ) =>
        observerLost ? "OBSERVER_LIMITED"
        : intended == 0 || missed / (double)intended > maxMissedFraction ? "GENERATOR_LIMITED"
        : p99Ms > sloMs || backlogSlope > slopeTolerance ? "UNSTABLE"
        : "VALID";

    public static bool InWindow(long observed, long start, long end) => observed >= start && observed < end;
}

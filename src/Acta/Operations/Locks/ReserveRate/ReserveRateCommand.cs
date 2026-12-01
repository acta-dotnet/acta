namespace Acta;

/// <summary>One turn to spend for a job from the rate meter of a rate name in a namespace.</summary>
internal sealed record ReserveRateCommand(
    int NamespaceId,
    string RateName,
    long JobId,
    int IntervalMilliseconds,
    int Burst,
    int GraceSeconds
);

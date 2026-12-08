using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// Worker-init guard against host/DB clock skew: reads the DB server clock a few times, keeps the tightest measurement,
/// and warns or fails when the offset from the local clock crosses the configured thresholds. A drifted host clock
/// silently corrupts lease-expiry and schedule math, so catching it at startup turns a class of hard-to-diagnose
/// distributed bugs into one clear failure. The DB clock is read through the supplied delegate (the real
/// <c>GetUtcNow</c> in production), not the schedule <c>IActaClock</c> tests substitute, so a fake-clock test never
/// trips the guard; the local clock comes from an injected <see cref="TimeProvider"/> for the same reason.
/// </summary>
internal sealed class ClockSkewValidator(
    Func<CancellationToken, Task<DateTime>> readDbNowUtc,
    TimeProvider localClock,
    TimeSpan warnThreshold,
    TimeSpan failThreshold,
    bool allowOverride,
    ILogger log,
    int sampleCount = ClockSkewValidator.DefaultSampleCount
)
{
    private const int DefaultSampleCount = 3;

    /// <summary>Skew above which worker init logs a warning.</summary>
    public static readonly TimeSpan DefaultWarnThreshold = TimeSpan.FromSeconds(2);

    /// <summary>Skew above which worker init fails, unless <c>AllowClockSkew</c> is set.</summary>
    public static readonly TimeSpan DefaultFailThreshold = TimeSpan.FromSeconds(10);

    private readonly int _sampleCount = sampleCount < 1 ? 1 : sampleCount;

    /// <summary>
    /// Measure skew and apply the threshold policy. Throws <see cref="InvalidOperationException"/> when
    /// the skew exceeds the fail threshold and <c>AllowClockSkew</c> is not set; otherwise returns the
    /// verdict (logging a warning in the warn / allowed-fail bands).
    /// </summary>
    public async Task<ClockSkewVerdict> ValidateAsync(string namespaceName, CancellationToken ct)
    {
        var sample = await MeasureBestAsync(ct);
        var magnitude = sample.Skew.Duration();
        var skewSeconds = sample.Skew.TotalSeconds;

        if (magnitude <= warnThreshold)
        {
            return ClockSkewVerdict.WithinTolerance;
        }

        if (magnitude <= failThreshold)
        {
            if (log.IsEnabled(LogLevel.Warning))
            {
                ActaLog.ClockSkewOverWarnThreshold(
                    log,
                    (long)sample.Skew.TotalMilliseconds,
                    namespaceName,
                    $"warn threshold {warnThreshold.TotalMilliseconds:F0}ms, round-trip {sample.RoundTrip.TotalMilliseconds:F0}ms"
                );
            }
            return ClockSkewVerdict.Warned;
        }

        if (allowOverride)
        {
            if (log.IsEnabled(LogLevel.Warning))
            {
                ActaLog.ClockSkewOverFailThresholdAllowed(
                    log,
                    (long)sample.Skew.TotalMilliseconds,
                    namespaceName,
                    $"fail threshold {failThreshold.TotalMilliseconds:F0}ms"
                );
            }
            return ClockSkewVerdict.ExceededButAllowed;
        }

        throw new InvalidOperationException(
            $"Worker clock skew {skewSeconds:F3}s (DB clock vs local clock) exceeds the {failThreshold.TotalSeconds:F0}s fail "
                + $"threshold for namespace '{namespaceName}'. Synchronize the host clock (e.g. NTP) so it matches the database "
                + "server, or set JobsOptions.Advanced.AllowClockSkew = true to override."
        );
    }

    private async Task<ClockSkewSample> MeasureBestAsync(CancellationToken ct)
    {
        var samples = new List<ClockSkewSample>(_sampleCount);
        for (var i = 0; i < _sampleCount; i++)
        {
            var before = localClock.GetUtcNow().UtcDateTime;
            var dbNow = await readDbNowUtc(ct);
            var after = localClock.GetUtcNow().UtcDateTime;
            samples.Add(ClockSkewSample.From(before, dbNow, after));
        }

        return ClockSkewSample.Best(samples);
    }
}

/// <summary>
/// One clock-skew measurement: the estimated offset of the DB clock from the local clock, plus the round-trip it
/// cost to read the DB clock. The DB instant is sampled at some unknown point inside the round-trip, so the local
/// clock at that point is estimated as the midpoint of the two bracketing local reads; the estimate's uncertainty is
/// bounded by half the round-trip, which is why the validator keeps the sample with the smallest round-trip.
/// </summary>
internal readonly struct ClockSkewSample
{
    public readonly TimeSpan Skew;
    public readonly TimeSpan RoundTrip;

    public ClockSkewSample(TimeSpan Skew, TimeSpan RoundTrip)
    {
        this.Skew = Skew;
        this.RoundTrip = RoundTrip;
    }

    /// <summary>
    /// Build a sample from a DB read bracketed by two local reads. <paramref name="dbNowUtc"/> minus the
    /// local midpoint is the signed skew (positive when the DB clock leads the local clock).
    /// </summary>
    public static ClockSkewSample From(DateTime localBeforeUtc, DateTime dbNowUtc, DateTime localAfterUtc)
    {
        var roundTrip = localAfterUtc - localBeforeUtc;
        var localMidpoint = localBeforeUtc + TimeSpan.FromTicks(roundTrip.Ticks / 2);
        return new ClockSkewSample(dbNowUtc - localMidpoint, roundTrip);
    }

    /// <summary>
    /// The most accurate sample: the one with the smallest round-trip, whose skew estimate has the
    /// tightest uncertainty bound.
    /// </summary>
    public static ClockSkewSample Best(IReadOnlyList<ClockSkewSample> samples)
    {
        var best = samples[0];
        for (var i = 1; i < samples.Count; i++)
        {
            if (samples[i].RoundTrip < best.RoundTrip)
            {
                best = samples[i];
            }
        }

        return best;
    }
}

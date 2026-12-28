using System.Globalization;

namespace Acta;

/// <summary>
/// Typed backoff policy: a capped exponential curve with symmetric jitter, the single growth shape the engine
/// applies, held as its four persisted scalars (initial delay, max delay, multiplier, jitter).
/// <see cref="DelayFor"/> answers the delay it gives an attempt, the one an automatic retry waits.
/// <see cref="Parse"/> reads the DSL a <c>[Job]</c> <c>Backoff</c> or an operator override carries, and
/// <see cref="ToString"/> writes it back for one built with <see cref="Fixed"/> or <see cref="Exponential"/>.
/// </summary>
public readonly record struct Backoff
{
    /// <summary>
    /// The largest multiplier the factory, the DSL and the generator's BackoffExpressionValidator take: a curve that
    /// steep is its first delay, a step, and then its cap. A release may raise it and never lowers it.
    /// </summary>
    internal const double MaxMultiplier = 1000;

    private Backoff(TimeSpan initialDelay, TimeSpan maxDelay, double multiplier, double jitter)
    {
        InitialDelay = initialDelay;
        MaxDelay = maxDelay;
        Multiplier = multiplier;
        Jitter = jitter;
    }

    /// <summary>Delay before the first retry; the curve grows from here.</summary>
    public TimeSpan InitialDelay { get; }

    /// <summary>Ceiling the grown delay is clamped to.</summary>
    public TimeSpan MaxDelay { get; }

    /// <summary>Per-attempt growth factor; 1.0 is a flat (fixed) curve.</summary>
    public double Multiplier { get; }

    /// <summary>Symmetric jitter fraction in [0, 1] applied to the capped delay.</summary>
    public double Jitter { get; }

    /// <summary>
    /// Framework default: 1 minute growing to 1 day, doubling each attempt, with 10% jitter. Over the
    /// default 15 attempts that is a retry horizon of roughly four and a half days, so a dependency
    /// that fails on a Friday evening still has attempts left when someone reads the alert on Monday.
    /// </summary>
    public static Backoff Default => Exponential(TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));

    /// <summary>
    /// Constant <paramref name="delay"/> before every retry (multiplier 1.0, no growth), with 10% jitter by default.
    /// Call <see cref="WithJitter"/> with <c>0</c> for an unjittered delay.
    /// </summary>
    public static Backoff Fixed(TimeSpan delay)
    {
        return delay < TimeSpan.Zero
            ? throw new ArgumentOutOfRangeException(nameof(delay), delay, "Delay must not be negative.")
            : new Backoff(delay, delay, multiplier: 1.0, jitter: 0.1);
    }

    /// <summary>
    /// Exponential growth from <paramref name="initial"/>, clamped at <paramref name="max"/>, scaling
    /// by <paramref name="multiplier"/> per failed attempt, with 10% jitter by default.
    /// Call <see cref="WithJitter"/> with <c>0</c> for an unjittered curve.
    /// </summary>
    public static Backoff Exponential(TimeSpan initial, TimeSpan max, double multiplier = 2.0)
    {
        if (initial < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initial), initial, "Initial delay must not be negative.");
        }
        if (max < initial)
        {
            throw new ArgumentOutOfRangeException(nameof(max), max, "Max delay must not be less than the initial delay.");
        }
        return !double.IsFinite(multiplier) || multiplier is < 1.0 or > MaxMultiplier
            ? throw new ArgumentOutOfRangeException(nameof(multiplier), multiplier, "Multiplier must be between 1.0 and 1000.")
            : new Backoff(initial, max, multiplier, jitter: 0.1);
    }

    /// <summary>
    /// Returns a copy with the symmetric jitter fraction set; must be in [0, 1].
    /// </summary>
    public Backoff WithJitter(double fraction)
    {
        return !double.IsFinite(fraction) || fraction is < 0.0 or > 1.0
            ? throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "Jitter must be in [0, 1].")
            : new Backoff(InitialDelay, MaxDelay, Multiplier, fraction);
    }

    /// <summary>
    /// The delay after <paramref name="attempt"/>, in the whole seconds an automatic retry waits: <see cref="InitialDelay"/>
    /// after the first, then <see cref="Multiplier"/> times longer after each, up to <see cref="MaxDelay"/>. An attempt below
    /// one counts as one. Jitter is drawn at each call, so a handler that also logs the delay calls this once. A handler
    /// that polls passes its execution number, <c>ctx.RescheduleAsync(Poll.DelayFor(ctx.ExecutionNumber))</c>, or a count of
    /// its own where a concurrency key or a rate limit can turn the job away, since each such claim moves that number too.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="MaxDelay"/> is longer than <see cref="int.MaxValue"/> seconds.</exception>
    public TimeSpan DelayFor(long attempt) => TimeSpan.FromSeconds(BackoffSchedule.ComputeDelaySeconds(attempt, this));

    /// <summary>Parses Acta's backoff DSL, e.g. <c>1m..8h x2 ~10%</c>.</summary>
    public static Backoff Parse(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var parts = expression.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new FormatException("Backoff expression must not be blank.");
        }

        var range = parts[0];
        var dots = range.IndexOf("..", StringComparison.Ordinal);
        var ranged = dots >= 0;
        var initial = DurationSyntax.ParseDuration(ranged ? range[..dots] : range);
        var max = ranged ? DurationSyntax.ParseDuration(range[(dots + 2)..]) : initial;
        if (max < initial)
        {
            throw new ArgumentOutOfRangeException(nameof(expression), expression, "Max delay must not be less than the initial delay.");
        }

        var multiplier = ranged ? 2.0 : 1.0;
        var jitter = 0.1;
        var seenMultiplier = false;
        var seenJitter = false;

        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.StartsWith('x'))
            {
                if (seenMultiplier)
                {
                    throw new FormatException("Backoff expression must not specify more than one multiplier clause.");
                }
                seenMultiplier = true;
                multiplier = ParsePositiveNumber(part[1..], nameof(multiplier));
            }
            else if (part.StartsWith('~'))
            {
                if (seenJitter)
                {
                    throw new FormatException("Backoff expression must not specify more than one jitter clause.");
                }
                seenJitter = true;
                jitter = ParseJitter(part);
            }
            else
            {
                throw new FormatException($"'{part}' is not a valid backoff clause.");
            }
        }

        return new Backoff(initial, max, multiplier, jitter);
    }

    /// <summary>Tries to parse Acta's backoff DSL.</summary>
    public static bool TryParse(string? expression, out Backoff backoff)
    {
        backoff = default;
        if (expression is null)
        {
            return false;
        }

        try
        {
            backoff = Parse(expression);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public override string ToString()
    {
        var ranged = MaxDelay != InitialDelay;
        var text = ranged ? $"{FormatDuration(InitialDelay)}..{FormatDuration(MaxDelay)}" : FormatDuration(InitialDelay);
        if (ranged || Multiplier != 1.0)
        {
            text += $" x{FormatNumber(Multiplier)}";
        }
        text += $" ~{FormatNumber(Jitter * 100)}%";
        return text;
    }

    private static double ParsePositiveNumber(string text, string name)
    {
        return
            !double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number)
            || number is < 1.0 or > MaxMultiplier
            ? throw new FormatException($"{name} must be between 1.0 and 1000.")
            : number;
    }

    private static double ParseJitter(string text)
    {
        var number = text.StartsWith('~') ? text[1..] : throw new FormatException($"'{text}' is not a valid backoff clause.");

        if (!number.EndsWith('%'))
        {
            throw new FormatException("Jitter must be a percentage.");
        }

        if (!double.TryParse(number[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent))
        {
            throw new FormatException("Jitter must be a percentage.");
        }

        return !double.IsFinite(percent) || percent is < 0.0 or > 100.0
            ? throw new FormatException("Jitter must be between 0% and 100%.")
            : percent / 100.0;
    }

    private static string FormatDuration(TimeSpan value)
    {
        if (value == TimeSpan.Zero)
        {
            return "0s";
        }
        if (value.Ticks % TimeSpan.TicksPerDay == 0)
        {
            return FormatNumber(value.TotalDays) + "d";
        }
        if (value.Ticks % TimeSpan.TicksPerHour == 0)
        {
            return FormatNumber(value.TotalHours) + "h";
        }
        if (value.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            return FormatNumber(value.TotalMinutes) + "m";
        }
        if (value.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            return FormatNumber(value.TotalSeconds) + "s";
        }
        // A delay finer than a millisecond is written rounded up to one, so read back it retries after the same whole seconds.
        var milliseconds = value.Ticks / TimeSpan.TicksPerMillisecond + (value.Ticks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);
        return milliseconds.ToString(CultureInfo.InvariantCulture) + "ms";
    }

    private static string FormatNumber(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}

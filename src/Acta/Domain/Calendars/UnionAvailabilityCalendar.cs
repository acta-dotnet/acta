using System.Runtime.ExceptionServices;

namespace Acta;

/// <summary>
/// The <c>union</c> of availability calendars: open whenever any operand is. The answered window is grown backwards and
/// forwards over every operand's touching windows, so the operands' own merging is not relied on: forwards up to
/// <see cref="AvailabilityAlgebra.MaxAhead"/> past the asked instant, so a run that ends is answered whole and its end is
/// its own, and backwards up to <see cref="AvailabilityAlgebra.MaxBehind"/> before it. An operand open without a break,
/// as an always-open week is, would otherwise be followed to the ends of the calendar. A closed operand is passed over
/// while another answers; with none answering, the union is closed as that operand is.
/// </summary>
internal sealed class UnionAvailabilityCalendar(IReadOnlyList<IActaAvailabilityCalendar> operands) : IActaAvailabilityCalendar
{
    public CalendarWindow? GetWindowAtOrAfter(AvailabilityContext context)
    {
        var asked = context.AtOrAfterUtc;
        var reach = asked > DateTime.MinValue + AvailabilityAlgebra.MaxBehind ? asked - AvailabilityAlgebra.MaxBehind : DateTime.MinValue;
        var horizon = AvailabilityAlgebra.Horizon(asked);
        CalendarWindow? earliest = null;
        ExceptionDispatchInfo? closed = null;
        foreach (var operand in operands)
        {
            try
            {
                if (operand.GetWindowAtOrAfter(context) is { } w && (earliest is null || w.StartUtc < earliest.Value.StartUtc))
                {
                    earliest = w;
                }
            }
            catch (CalendarClosedException ex)
            {
                closed ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        if (earliest is not { } first)
        {
            closed?.Throw();
            return null;
        }

        // A run of more touching windows than the bounds is answered as far as it was followed: that much is open time,
        // and the next question continues from its end. Intersection and subtraction have no answer to give at the
        // bound, so they are closed there.
        var start = first.StartUtc;
        var end = first.EndUtc;
        for (var (grown, hops) = (true, 0); grown && start > reach && hops < AvailabilityAlgebra.MaxHops; hops++)
        {
            grown = false;
            var before = new AvailabilityContext(start.AddTicks(-1), context.TimeZone);
            foreach (var operand in operands)
            {
                if (AvailabilityAlgebra.OpenWindow(operand, before) is { } w && w.StartUtc < start && w.EndUtc >= start)
                {
                    start = w.StartUtc;
                    grown = true;
                }
            }
        }

        for (var hops = 0; end is { } e && e < horizon && hops < AvailabilityAlgebra.MaxHops; hops++)
        {
            var grown = false;
            var at = new AvailabilityContext(e, context.TimeZone);
            foreach (var operand in operands)
            {
                if (AvailabilityAlgebra.OpenWindow(operand, at) is { } w && w.StartUtc <= e && (w.EndUtc is null || w.EndUtc > e))
                {
                    end = w.EndUtc;
                    grown = true;
                    break;
                }
            }

            if (!grown)
            {
                break;
            }
        }

        return new CalendarWindow(start, end);
    }
}

/// <summary>What the composed availability kinds share: the bounds on how far one answer may step.</summary>
internal static class AvailabilityAlgebra
{
    public const int MaxHops = 10_000;

    /// <summary>
    /// How far past the asked instant a union follows touching windows: as far as a weekly calendar scans, beyond which
    /// a run cannot be told from an endless one.
    /// </summary>
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(WeeklyAvailabilityCalendar.MaxScanDays);

    /// <summary>
    /// How far before the asked instant a union follows touching windows: a month. A caller reads only whether the
    /// instant is inside, so the start goes back no further than a reader of the window needs.
    /// </summary>
    public static readonly TimeSpan MaxBehind = TimeSpan.FromDays(31);

    /// <summary>The last instant a composed kind looks at when asked about <paramref name="asked"/>.</summary>
    public static DateTime Horizon(DateTime asked) => asked < DateTime.MaxValue - MaxAhead ? asked + MaxAhead : DateTime.MaxValue;

    /// <summary>The operand's window, or null where it is closed for good: such an operand opens nothing.</summary>
    public static CalendarWindow? OpenWindow(IActaAvailabilityCalendar operand, AvailabilityContext context)
    {
        try
        {
            return operand.GetWindowAtOrAfter(context);
        }
        catch (CalendarClosedException)
        {
            return null;
        }
    }

    public static CalendarClosedException Closed(string kind, DateTime at) =>
        new(
            $"The {kind} availability has no open window within {MaxAhead.Days} days or {MaxHops} windows of {at:O}; the operands do not open together."
        );
}

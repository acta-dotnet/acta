using System.Text.RegularExpressions;

namespace Acta;

/// <summary>
/// Validates schedule and calendar time-zone identifiers against the portable IANA rule (<c>"UTC"</c> or
/// <c>Area/Location</c> syntax).
/// </summary>
internal static partial class TimeZoneSyntax
{
    [GeneratedRegex(@"^[A-Za-z]+(/[A-Za-z0-9_+-]+)+\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    internal static partial Regex IanaZoneId();

    /// <summary>True when <paramref name="id"/> is <c>"UTC"</c> or matches IANA <c>Area/Location</c> syntax.</summary>
    internal static bool IsValidIanaOrUtc(string id) => id == "UTC" || IanaZoneId().IsMatch(id);
}

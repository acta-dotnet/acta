using System;

namespace Acta.Generators;

/// <summary>
/// The name rules <c>NameSyntax</c> applies at runtime: strict dotted kebab (<c>[a-z][a-z0-9-]*</c>) for code/catalog
/// identifiers (jobs, namespaces, calendars, rate meters, alert channels, payload formats), and data names
/// (<c>[a-z0-9][a-z0-9_-]*</c> without trailing <c>-</c> or <c>_</c>) for schedules and lanes. The bare <c>sys</c> and
/// the <c>sys.</c> prefix belong to Acta and pass only when <c>allowSystemPrefix</c> is set.
/// </summary>
internal static class KebabName
{
    private const string SystemPrefix = "sys.";

    /// <summary>True for a strict dotted kebab name within the length cap, outside the reserved names unless allowed.</summary>
    public static bool IsValid(string name, int maxLength, bool allowSystemPrefix = false) =>
        Check(name, maxLength, allowSystemPrefix, strict: true);

    /// <summary>True for a relaxed data name within the length cap, outside the reserved names unless allowed.</summary>
    public static bool IsValidDataName(string name, int maxLength, bool allowSystemPrefix = false) =>
        Check(name, maxLength, allowSystemPrefix, strict: false);

    private static bool Check(string name, int maxLength, bool allowSystemPrefix, bool strict)
    {
        if (string.IsNullOrEmpty(name) || name.Length > maxLength)
        {
            return false;
        }
        if (!allowSystemPrefix && (name == "sys" || name.StartsWith(SystemPrefix, StringComparison.Ordinal)))
        {
            return false;
        }

        var start = 0;
        for (var dot = name.IndexOf('.'); dot >= 0; dot = name.IndexOf('.', start))
        {
            if (!IsSegment(name, start, dot, strict))
            {
                return false;
            }
            start = dot + 1;
        }
        return IsSegment(name, start, name.Length, strict);
    }

    private static bool IsSegment(string text, int start, int end, bool strict)
    {
        if (start >= end)
        {
            return false;
        }

        var first = text[start];
        var last = text[end - 1];
        if (strict)
        {
            if (first < 'a' || first > 'z' || last == '-')
            {
                return false;
            }
        }
        else if (!((first >= 'a' && first <= 'z') || (first >= '0' && first <= '9')) || last == '-' || last == '_')
        {
            return false;
        }

        for (var i = start + 1; i < end; i++)
        {
            var c = text[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-') && (strict || c != '_'))
            {
                return false;
            }
        }
        return true;
    }
}

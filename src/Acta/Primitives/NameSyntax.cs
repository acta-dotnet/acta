namespace Acta;

/// <summary>
/// The rule for a name, Acta's own vocabulary: namespaces, job names, schedules, signals, steps, lanes, tenants, rate
/// meters, channels, and tag names. A name is ASCII dotted kebab: one or more <c>[a-z][a-z0-9-]*</c> segments without
/// a trailing <c>-</c>, joined by <c>.</c>. Names are case-insensitive: <see cref="Canonicalize"/> trims and lowercases
/// the input, so every stored name is lowercase and <c>Billing.Send</c> is <c>billing.send</c>.
/// </summary>
internal static class NameSyntax
{
    /// <summary>The system reservation prefix: names under it belong to Acta (<c>sys.retention</c>).</summary>
    public const string SystemPrefix = "sys.";

    /// <summary>The bare reserved name: the seeded <c>sys</c> namespace.</summary>
    public const string ReservedSystemName = "sys";

    /// <summary>The seeded <c>sys</c> namespace's id: cross-namespace audit events and the shared calendar catalog live under it.</summary>
    public const int SystemNamespaceId = 1;

    /// <summary>Default length cap (64 chars): namespaces, payload format names, and worker names.</summary>
    public const int DefaultMaxLength = 64;

    /// <summary>Extended length cap (128 chars): job names, checkpoint names (variable, signal, timer), step names, lanes, tenants,
    /// channel and tag names, and caller-supplied keys.</summary>
    public const int ExtendedMaxLength = 128;

    /// <summary>
    /// Whether <paramref name="c"/> is white space, which a key, a segment and an <see cref="ActaName"/> lose at their ends:
    /// one of the 25 characters <see cref="string.Trim()"/> took off in .NET 10. Listed so that no later table of a
    /// runtime's changes a stored key or name.
    /// </summary>
    public static bool IsWhiteSpace(char c) =>
        c <= ' '
            ? c is ' ' or (>= '\t' and <= '\r')
            : c >= '\u0085'
                && c
                    is '\u0085'
                        or '\u00A0'
                        or '\u1680'
                        or (>= '\u2000' and <= '\u200A')
                        or '\u2028'
                        or '\u2029'
                        or '\u202F'
                        or '\u205F'
                        or '\u3000';

    /// <summary>
    /// <paramref name="text"/> without the white space at its two ends, and without each <c>-</c> and <c>_</c> there
    /// when <paramref name="dashes"/> is set, as a piece of an <see cref="ActaName"/> loses them.
    /// </summary>
    public static ReadOnlySpan<char> Trim(ReadOnlySpan<char> text, bool dashes = false)
    {
        var start = 0;
        while (start < text.Length && IsEnd(text[start], dashes))
        {
            start++;
        }

        var end = text.Length;
        while (end > start && IsEnd(text[end - 1], dashes))
        {
            end--;
        }

        return text[start..end];
    }

    private static bool IsEnd(char c, bool dashes) => IsWhiteSpace(c) || (dashes && c is '-' or '_');

    /// <summary><paramref name="text"/> without the white space at its two ends: itself where it has none there.</summary>
    public static string Trimmed(string text) =>
        text.Length > 0 && (IsWhiteSpace(text[0]) || IsWhiteSpace(text[^1])) ? Trim(text).ToString() : text;

    /// <summary>Whether <paramref name="text"/> holds nothing but white space.</summary>
    public static bool IsBlank(ReadOnlySpan<char> text) => Trim(text).IsEmpty;

    /// <summary>
    /// Whether <paramref name="text"/> starts with <c>sys</c> in either case of those three letters. Written out, so that
    /// a runtime's casing table has no say in what a key or an <see cref="ActaName"/> may not be.
    /// </summary>
    public static bool StartsWithSystemName(ReadOnlySpan<char> text) =>
        text.Length >= 3 && (text[0] | 0x20) == 's' && (text[1] | 0x20) == 'y' && (text[2] | 0x20) == 's';

    /// <summary>True if <paramref name="value"/> starts with <see cref="SystemPrefix"/>.</summary>
    public static bool StartsWithSystemPrefix(string value) =>
        value is not null && value.StartsWith(SystemPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Returns the stored form of a strict dotted-kebab name (namespaces, jobs, formats, calendars, rate meters, and
    /// alert channels): trimmed and lowercased, segments matching <c>[a-z][a-z0-9-]*</c> without trailing hyphens.
    /// </summary>
    public static string Canonicalize(string value, string paramName, int maxLength = DefaultMaxLength, bool reserveSystem = false)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        var canonical = value.Trim().ToLowerInvariant();
        return Problem(value, canonical, maxLength, reserveSystem, strict: true) is { } problem
            ? throw new ArgumentException(problem, paramName)
            : canonical;
    }

    /// <summary>
    /// Returns the stored form of a runtime data name (lanes, tenants, schedules, tags, and external signal/state reads):
    /// trimmed and lowercased, segments matching <c>[a-z0-9][a-z0-9_-]*</c> without a trailing <c>-</c> or <c>_</c>.
    /// </summary>
    public static string CanonicalizeDataName(string value, string paramName, int maxLength = ExtendedMaxLength, bool reserveSystem = false)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        var canonical = value.Trim().ToLowerInvariant();
        return Problem(value, canonical, maxLength, reserveSystem, strict: false) is { } problem
            ? throw new ArgumentException(problem, paramName)
            : canonical;
    }

    /// <summary>
    /// <see cref="CanonicalizeDataName"/> for a name a handler records (a step, variable, signal, timer, or child): a
    /// name that breaks the rule throws <see cref="InvalidDurableNameException"/>, which fails the job at once.
    /// </summary>
    internal static string CanonicalizeDurable(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        var canonical = value.Trim().ToLowerInvariant();
        return Problem(value, canonical, ExtendedMaxLength, reserveSystem: true, strict: false) is { } problem
            ? throw new InvalidDurableNameException(problem, paramName)
            : canonical;
    }

    /// <summary>Whether <paramref name="value"/> is already in the stored form of a name a handler records.</summary>
    internal static bool IsStoredName(string value) =>
        Problem(value, value, ExtendedMaxLength, reserveSystem: false, strict: false) is null;

    /// <summary>Whether <see cref="CanonicalizeDataName"/> takes <paramref name="value"/> with the system names reserved.</summary>
    internal static bool IsDataName(string value, int maxLength) =>
        Problem(value, value.Trim().ToLowerInvariant(), maxLength, reserveSystem: true, strict: false) is null;

    private static readonly System.Buffers.SearchValues<char> s_ledgerNameChars = System.Buffers.SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyz0123456789-"
    );

    /// <summary>The longest ledger name, the width of <c>ledgers.ledger_name</c>.</summary>
    internal const int MaxLedgerNameLength = 16;

    /// <summary>
    /// Whether <paramref name="value"/> is a ledger name, <c>[a-z](?:[a-z0-9-]{0,14}[a-z0-9])?</c>: 1 to 16 lowercase
    /// letters, digits, and hyphens, a letter first and no hyphen last.
    /// </summary>
    internal static bool IsLedgerName(string value) =>
        value.Length is >= 1 and <= MaxLedgerNameLength
        && value[0] is >= 'a' and <= 'z'
        && value[^1] != '-'
        && !value.AsSpan().ContainsAnyExcept(s_ledgerNameChars);

    private static string? Problem(string value, string canonical, int maxLength, bool reserveSystem, bool strict) =>
        canonical.Length == 0 ? "Identifier must not be empty."
        : canonical.Length > maxLength ? $"Identifier must not exceed {maxLength} characters (got {canonical.Length})."
        : !IsDotted(canonical, strict)
            ? (
                strict
                    ? $"Identifier '{value}' is not kebab-case or dotted-kebab (each segment must match `[a-z][a-z0-9-]*`)."
                    : $"Identifier '{value}' is not a valid name (each segment must match `[a-z0-9][a-z0-9_-]*` without a trailing `-` or `_`)."
            )
        : reserveSystem && canonical == ReservedSystemName
            ? $"Identifier '{value}' is reserved for system-internal names (the bare name '{ReservedSystemName}' and the '{SystemPrefix}' prefix are both reserved)."
        : reserveSystem && StartsWithSystemPrefix(canonical)
            ? $"Identifier '{value}' uses the reserved system prefix '{SystemPrefix}': reserved for system-internal names."
        : null;

    private static bool IsDotted(string value, bool strict)
    {
        var start = 0;
        while (true)
        {
            var dot = value.IndexOf('.', start);
            var end = dot < 0 ? value.Length : dot;
            if (!IsSegment(value.AsSpan(start, end - start), strict))
            {
                return false;
            }

            if (dot < 0)
            {
                return true;
            }

            start = dot + 1;
        }
    }

    private static bool IsSegment(ReadOnlySpan<char> segment, bool strict)
    {
        if (segment.Length == 0)
        {
            return false;
        }

        if (strict)
        {
            if (segment[0] is < 'a' or > 'z' || segment[^1] == '-')
            {
                return false;
            }
        }
        else if (segment[0] is not ((>= 'a' and <= 'z') or (>= '0' and <= '9')) || segment[^1] is '-' or '_')
        {
            return false;
        }

        foreach (var c in segment[1..])
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') && (strict || c != '_'))
            {
                return false;
            }
        }

        return true;
    }
}

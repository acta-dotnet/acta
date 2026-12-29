namespace Acta;

/// <summary>
/// The rule for a key, the caller's own identity: idempotency, concurrency, lock, alert deduplication, and
/// correlation keys. A key is any text, as a person's name is: <c>auth0|123</c>, <c>ORDER#42</c> and a customer's
/// name in any script are keys. It is stored trimmed and compared exactly, so two keys that differ by case, or by how
/// an accented letter is composed, are two keys. Its length counts UTF-16 code units, as a string's does. A control
/// character is refused, because a key is printed as it is into logs, events and alerts, and a NUL and a surrogate
/// without its pair because the three databases do not store them alike.
/// </summary>
internal static class KeySyntax
{
    /// <summary>What a key over its length is refused with.</summary>
    public static string TooLong(long length, int maxLength) => $"Key length {length} exceeds the {maxLength}-char limit.";

    /// <summary>
    /// Returns the stored form of a key: <paramref name="value"/> trimmed, with its case. Throws
    /// <see cref="ArgumentNullException"/> when it is null, and <see cref="ArgumentException"/> when the trimmed key is
    /// empty, longer than <paramref name="maxLength"/>, or holds a control character or an unpaired surrogate.
    /// </summary>
    public static string Canonicalize(string value, string paramName, int maxLength = NameSyntax.ExtendedMaxLength)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        return Refusal(value, maxLength, out var key) is { } refusal ? throw new ArgumentException(refusal, paramName) : key;
    }

    /// <summary>Whether <see cref="Canonicalize"/> takes <paramref name="value"/>.</summary>
    public static bool IsKey(string value) => Refusal(value, NameSyntax.ExtendedMaxLength, out _) is null;

    /// <summary>What <see cref="Canonicalize"/> refuses <paramref name="value"/> for, or null with its stored form in <paramref name="key"/>.</summary>
    private static string? Refusal(string value, int maxLength, out string key)
    {
        key = NameSyntax.Trimmed(value);
        if (key.Length == 0)
        {
            return "Key must be non-whitespace.";
        }

        if (key.Length > maxLength)
        {
            return TooLong(key.Length, maxLength);
        }

        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            var paired = char.IsHighSurrogate(c) && i + 1 < key.Length && char.IsLowSurrogate(key[i + 1]);
            if (char.IsControl(c) || (char.IsSurrogate(c) && !paired))
            {
                return "Key must not hold a control character, such as a tab or a line break, or a surrogate without its pair.";
            }
            if (paired)
            {
                i++;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the stored form of an idempotency key at enqueue: <see cref="Canonicalize"/>, and no key under <c>sys.</c>
    /// in any case, because the deduplication index also holds the system jobs' keys (<c>sys.retention</c>). Lookups use
    /// <see cref="Canonicalize"/> alone, so a system job's key still resolves.
    /// </summary>
    public static string CanonicalizeIdempotencyKey(string value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        return IdempotencyKeyRefusal(value, out var key) is { } refusal ? throw new ArgumentException(refusal, paramName) : key;
    }

    /// <summary><see cref="CanonicalizeIdempotencyKey"/> for a text from outside: false where that one throws, a null included.</summary>
    public static bool TryCanonicalizeIdempotencyKey(string? value, out string key)
    {
        key = "";
        return value is not null && IdempotencyKeyRefusal(value, out key) is null;
    }

    private static string? IdempotencyKeyRefusal(string value, out string key) =>
        Refusal(value, NameSyntax.ExtendedMaxLength, out key) is { } refusal ? refusal
        : NameSyntax.StartsWithSystemName(key) && key.Length > 3 && key[3] == '.'
            ? $"Key '{key}' uses the reserved system prefix '{NameSyntax.SystemPrefix}': reserved for system-internal names."
        : null;
}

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
    /// <summary>
    /// Returns the stored form of a key: <paramref name="value"/> trimmed, with its case. Throws
    /// <see cref="ArgumentNullException"/> when it is null, and <see cref="ArgumentException"/> when the trimmed key is
    /// empty, longer than <paramref name="maxLength"/>, or holds a control character or an unpaired surrogate.
    /// </summary>
    public static string Canonicalize(string value, string paramName, int maxLength = NameSyntax.ExtendedMaxLength)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Key must be non-whitespace.", paramName);
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Key length {trimmed.Length} exceeds the {maxLength}-char limit.", paramName);
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            var paired = char.IsHighSurrogate(c) && i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]);
            if (char.IsControl(c) || (char.IsSurrogate(c) && !paired))
            {
                throw new ArgumentException(
                    "Key must not hold a control character, such as a tab or a line break, or a surrogate without its pair.",
                    paramName
                );
            }
            if (paired)
            {
                i++;
            }
        }

        return trimmed;
    }
}

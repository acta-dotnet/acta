using System.Buffers;

namespace Acta;

/// <summary>
/// The one check of a sequence's name, or of the start of one, made before it is bound, since a driver may cut a parameter
/// to its column's size and two names would then share a counter.
/// </summary>
internal static class SequenceName
{
    /// <summary>The ledger's own row of the table, where a database has no sequence to count lock acquires with.</summary>
    private const string FencingSequence = "locks_fence_seq";

    private static readonly SearchValues<char> s_nameChars = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-_.");

    /// <summary>The name as it is stored. A name a lane would refuse, and Acta's own, throw <see cref="ArgumentException"/>.</summary>
    public static string Canonicalize(string name)
    {
        var canonical = NameSyntax.CanonicalizeDataName(name, nameof(name), NameSyntax.DefaultMaxLength, reserveSystem: true);
        return canonical == FencingSequence ? throw new ArgumentException($"Sequence '{canonical}' is Acta's own.") : canonical;
    }

    /// <summary>
    /// The start of a name in the form names are stored in, null when it is blank. One longer than a name, or with a
    /// character no name holds, throws <see cref="ArgumentException"/>.
    /// </summary>
    public static string? CanonicalizePrefix(string? namePrefix)
    {
        if (string.IsNullOrWhiteSpace(namePrefix))
        {
            return null;
        }

        var canonical = namePrefix.Trim().ToLowerInvariant();
        return canonical.Length > NameSyntax.DefaultMaxLength || canonical.AsSpan().ContainsAnyExcept(s_nameChars)
            ? throw new ArgumentException(
                $"'{namePrefix}' starts no sequence's name: a name holds a-z, 0-9, '-', '_' and '.', up to {NameSyntax.DefaultMaxLength} characters.",
                nameof(namePrefix)
            )
            : canonical;
    }
}

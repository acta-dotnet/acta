using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Acta;

/// <summary>
/// A segment of a name or of a key, as a call passes it. A text, a whole number, a <see cref="Guid"/>, a
/// date and an instant become one by themselves, so a call passes the value and never writes this type. Nothing else
/// converts: an object passed in place of its id does not compile, where its <c>ToString</c> would give every object of
/// its type one name.
/// </summary>
public readonly record struct ActaSegment
{
    // Refuses half of a surrogate pair, where the lenient encoding would write the same bytes for every broken text.
    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private ActaSegment(string? text) => Text = text;

    internal string? Text { get; }

    /// <summary>
    /// The lowercase hex of the SHA-256 of the segments' UTF-8 text, joined by colons and otherwise exactly as given, so
    /// any tool recomputes it. A null or blank segment is refused: a hash is asked for to keep ids apart, and every
    /// missing id would share one. The segments are an array, since a literal null would arrive as an empty span and go
    /// unnoticed. Names and keys that hold the hash are stored: it never changes.
    /// </summary>
    internal static string Hash(ActaSegment first, ActaSegment[] more)
    {
        ArgumentNullException.ThrowIfNull(more);
        var text = new StringBuilder(Given(first, nameof(first)));
        foreach (var segment in more)
        {
            text.Append(':').Append(Given(segment, nameof(more)));
        }

        return Hash(s_strictUtf8.GetBytes(text.ToString()));

        static string Given(ActaSegment segment, string paramName)
        {
            ArgumentNullException.ThrowIfNull(segment.Text, paramName);
            return NameSyntax.IsBlank(segment.Text)
                ? throw new ArgumentException("A segment to hash must be non-whitespace.", paramName)
                : segment.Text;
        }
    }

    /// <summary>The lowercase hex of the SHA-256 of <paramref name="content"/>; empty content is refused.</summary>
    internal static string Hash(ReadOnlySpan<byte> content) =>
        content.IsEmpty
            ? throw new ArgumentException("Content to hash must hold a byte.", nameof(content))
            : Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>The SHA-256 of no bytes, by which a stream that held none is known.</summary>
    private const string HashOfNothing = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary><see cref="Hash(ReadOnlySpan{byte})"/> of what <paramref name="content"/> holds from its position to its end.</summary>
    internal static async Task<string> HashAsync(Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct));
        return hash == HashOfNothing ? throw new ArgumentException("Content to hash must hold a byte.", nameof(content)) : hash;
    }

    public static implicit operator ActaSegment(string? text) => new(text);

    public static implicit operator ActaSegment(long? number) => new(number?.ToString(CultureInfo.InvariantCulture));

    /// <summary>The id with its dashes, as <see cref="Guid.ToString()"/> writes it.</summary>
    public static implicit operator ActaSegment(Guid? id) => new(id?.ToString());

    /// <summary>The date as <c>yyyy-MM-dd</c>.</summary>
    public static implicit operator ActaSegment(DateOnly? date) => new(date?.ToString("O", CultureInfo.InvariantCulture));

    /// <summary>The instant in UTC, as <c>yyyy-MM-ddTHH:mm:ssZ</c> with the fraction of a second it has.</summary>
    public static implicit operator ActaSegment(DateTimeOffset? instant) =>
        new(instant?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));

    /// <summary>The character itself, which would otherwise convert as its number.</summary>
    public static implicit operator ActaSegment(char letter) => new(letter.ToString());

    /// <summary>The character itself, or no segment: a nullable character would otherwise convert as its number.</summary>
    public static implicit operator ActaSegment(char? letter) => new(letter?.ToString());
}

using System.Text.Json;
using System.Text.Unicode;

namespace Acta.AspNetCore;

/// <summary>
/// HTTP boundary validation constants and helpers local to <c>Acta.AspNetCore</c> so the adapter depends
/// solely on the public <c>Acta</c> SDK surface without <c>InternalsVisibleTo</c>.
/// </summary>
internal static class HttpBoundaryValidation
{
    public const int DefaultMaxJsonDepth = 64;
    public const int DefaultNameMaxLength = 64;
    public const int ExtendedNameMaxLength = 128;

    public const int TenantDisplayNameMaxLength = 128;
    public const int TenantDescriptionMaxLength = 512;
    public const int NamespaceOwnerTeamMaxLength = 512;
    public const int NamespaceDescriptionMaxLength = 512;

    private const string SystemPrefix = "sys.";
    private const string ReservedSystemName = "sys";

    /// <summary>
    /// Validates and folds a dotted-kebab identifier to lowercase, matching Acta's name syntax rules.
    /// </summary>
    public static string CanonicalizeName(string value, string paramName, int maxLength = DefaultNameMaxLength, bool reserveSystem = false)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        var canonical = value.Trim().ToLowerInvariant();
        return NameProblem(value, canonical, maxLength, reserveSystem) is { } problem
            ? throw new ArgumentException(problem, paramName)
            : canonical;
    }

    /// <summary>
    /// Validates that <paramref name="utf8"/> is one strict UTF-8 JSON value within <see cref="DefaultMaxJsonDepth"/>
    /// nesting levels and copies it into a <see cref="JobPayload"/>.
    /// </summary>
    public static JobPayload CopyJsonPayload(ReadOnlySpan<byte> utf8, string paramName)
    {
        CheckJsonDepth(utf8, paramName);
        return JobPayload.CopyBytes(JobPayloadFormat.Json, utf8);
    }

    /// <summary>
    /// Validates that <paramref name="utf8"/> is one strict UTF-8 JSON value within <see cref="DefaultMaxJsonDepth"/>
    /// nesting levels and wraps the owned array into a <see cref="JobPayload"/>.
    /// </summary>
    public static JobPayload FromOwnedJsonBytes(byte[] utf8, string paramName)
    {
        ArgumentNullException.ThrowIfNull(utf8, paramName);
        CheckJsonDepth(utf8, paramName);
        return JobPayload.FromBytes(JobPayloadFormat.Json, utf8);
    }

    private static void CheckJsonDepth(ReadOnlySpan<byte> bytes, string paramName)
    {
        if (bytes.Contains((byte)0) || !Utf8.IsValid(bytes))
        {
            throw new ArgumentException("A json payload must be valid UTF-8 with no NUL (0x00) byte.", paramName);
        }

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = DefaultMaxJsonDepth });
        try
        {
            if (reader.Read())
            {
                reader.Skip();
                if (!reader.Read())
                {
                    return;
                }
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"A json payload must be exactly one JSON value: {ex.Message}", paramName, ex);
        }

        throw new ArgumentException("A json payload must be exactly one JSON value.", paramName);
    }

    private static string? NameProblem(string value, string canonical, int maxLength, bool reserveSystem) =>
        canonical.Length == 0 ? "Identifier must not be empty."
        : canonical.Length > maxLength ? $"Identifier must not exceed {maxLength} characters (got {canonical.Length})."
        : !IsDottedKebab(canonical) ? $"Identifier '{value}' is not kebab-case or dotted-kebab (each segment must match `[a-z][a-z0-9-]*`)."
        : reserveSystem && canonical == ReservedSystemName
            ? $"Identifier '{value}' is reserved for system-internal names (the bare name '{ReservedSystemName}' and the '{SystemPrefix}' prefix are both reserved)."
        : reserveSystem && canonical.StartsWith(SystemPrefix, StringComparison.Ordinal)
            ? $"Identifier '{value}' uses the reserved system prefix '{SystemPrefix}': reserved for system-internal names."
        : null;

    private static bool IsDottedKebab(string value)
    {
        var start = 0;
        while (true)
        {
            var dot = value.IndexOf('.', start);
            var end = dot < 0 ? value.Length : dot;
            if (!IsKebab(value.AsSpan(start, end - start)))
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

    private static bool IsKebab(ReadOnlySpan<char> segment)
    {
        if (segment.Length == 0 || segment[0] is < 'a' or > 'z' || segment[^1] == '-')
        {
            return false;
        }

        foreach (var c in segment[1..])
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        return true;
    }
}

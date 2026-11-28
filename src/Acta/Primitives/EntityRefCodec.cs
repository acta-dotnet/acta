namespace Acta;

/// <summary>
/// The shared render/parse core behind every minted entity ref (<c>job_</c> / <c>alr_</c> / <c>wrk_</c>): the
/// prefix plus the Guid's 32 lowercase hex digits, its <c>N</c> format, and for an address an <c>@</c> and the ledger's
/// name. One implementation, so every ref type renders and parses identically; the typed shells (<see cref="JobRef"/>,
/// <see cref="AlertRef"/>, <see cref="WorkerRef"/>) carry only their prefix and the Guid conversions.
/// </summary>
internal static class EntityRefCodec
{
    public static string Render(string prefix, Guid value, string? ledger = null) =>
        ledger is null ? prefix + value.ToString("N") : prefix + value.ToString("N") + "@" + ledger;

    /// <summary>Parse a ref that carries no address, as a ledger's own ref never does.</summary>
    public static bool TryParse(string prefix, string? value, out Guid parsed) =>
        TryParse(prefix, value, out parsed, out var ledger) && ledger is null;

    /// <summary>
    /// Parse a ref: the exact prefix, then 32 hex digits in any casing, then nothing or an <c>@</c> and a ledger name as
    /// written. Another entity's prefix, the dashed Guid, the bare Guid, and anything else after the hex never parse.
    /// </summary>
    public static bool TryParse(string prefix, string? value, out Guid parsed, out string? ledger)
    {
        parsed = default;
        ledger = null;
        var end = prefix.Length + 32;

        // The exact span, since Guid parsing would otherwise forgive surrounding whitespace.
        if (
            value is null
            || value.Length < end
            || !value.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(value.AsSpan(prefix.Length, 32), "N", out parsed)
        )
        {
            return false;
        }

        ledger = value.Length > end && value[end] == '@' ? value[(end + 1)..] : null;
        return value.Length == end || (ledger is not null && NameSyntax.IsLedgerName(ledger));
    }

    /// <summary>
    /// The ledger name a ref is addressed to, as given: null for a bare ref, and an <see cref="ArgumentException"/> for
    /// anything that is not a ledger name.
    /// </summary>
    public static string? Ledger(string? ledger) =>
        ledger is null || NameSyntax.IsLedgerName(ledger)
            ? ledger
            : throw new ArgumentException(
                $"'{ledger}' is not a ledger name: a lowercase letter, then at most 15 lowercase letters, digits, or hyphens, the last not a hyphen.",
                nameof(ledger)
            );
}

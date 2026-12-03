namespace Acta;

/// <summary>
/// The shared render/parse core behind every minted entity ref (<c>job_</c> / <c>alr_</c> / <c>wrk_</c>): the
/// prefix plus the Guid's 32 lowercase hex digits, its <c>N</c> format, and for an address an <c>@</c> and the ledger's
/// name or its ref. One implementation, so every ref type renders and parses identically; the typed shells (<see cref="JobRef"/>,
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
    /// Parse a ref: the exact prefix, then 32 hex digits in any casing, then nothing or an <c>@</c> and a ledger's name
    /// as written or its ref. Another entity's prefix, the dashed Guid, the bare Guid, and anything else after the hex
    /// never parse.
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

        ledger = value.Length > end && value[end] == '@' ? Address(value[(end + 1)..]) : null;
        return value.Length == end || ledger is not null;
    }

    /// <summary>
    /// The ledger a ref is addressed to: null for a bare ref, and an <see cref="ArgumentException"/> for anything that is
    /// neither a ledger name nor a ledger ref.
    /// </summary>
    public static string? Ledger(string? ledger) =>
        ledger is null
            ? null
            : Address(ledger)
                ?? throw new ArgumentException(
                    $"'{ledger}' is neither a ledger name (a lowercase letter, then at most 15 lowercase letters, digits, or hyphens, "
                        + "the last not a hyphen) nor a ledger ref (ldg_ and 32 hex digits).",
                    nameof(ledger)
                );

    /// <summary>
    /// What a ref holds as its address: a ledger name as written, or a ledger ref, which outlives a rename, in its
    /// rendered form, so two addresses of one ledger by ref are equal. Null for any other text. A ledger ref's length is
    /// held first, so text with an address of its own never reaches the parser again.
    /// </summary>
    private static string? Address(string value) =>
        NameSyntax.IsLedgerName(value) ? value
        : value.Length == LedgerRef.Prefix.Length + 32 && TryParse(LedgerRef.Prefix, value, out var byRef) ? Render(LedgerRef.Prefix, byRef)
        : null;
}

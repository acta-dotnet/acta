using System.Text.Json.Serialization;

namespace Acta;

/// <summary>One ledger a host reaches.</summary>
/// <param name="LedgerName">The ledger's name; null for the host's own ledger while it has none.</param>
/// <param name="IsHome">Whether it is the host's own ledger, the one its top-level <c>Use{Provider}</c> selects.</param>
/// <param name="ApiUrl">Where the ledger's HTTP API is mounted, as its line's <c>UseApi</c> took it, with no trailing
/// slash; null for the host's own ledger and for a line with no URL. The JSON omits it.</param>
public sealed record ListLedgersItem(string? LedgerName, bool IsHome, [property: JsonIgnore] string? ApiUrl);

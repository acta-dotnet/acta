using System.Data.Common;

namespace Acta;

/// <summary>
/// The deploy's transaction, and the configured name, display name and description, each null when none is.
/// </summary>
internal sealed record RegisterLedgerCommand(DbTransaction Transaction, string? LedgerName, string? DisplayName, string? Description);

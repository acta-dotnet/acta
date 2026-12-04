using System.Data.Common;

namespace Acta;

/// <summary>
/// The deploy's transaction, the ref a first deploy gives the ledger, and the configured name, display name and
/// description, each null when none is.
/// </summary>
internal sealed record RegisterLedgerCommand(
    DbTransaction Transaction,
    LedgerRef LedgerRef,
    string? LedgerName,
    string? DisplayName,
    string? Description
);

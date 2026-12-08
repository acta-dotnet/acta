using System.Data.Common;

namespace Acta;

/// <summary>
/// The deploy's transaction, and the configured name, display name and description, each null when none is.
/// </summary>
internal sealed class RegisterLedgerCommand
{
    public readonly DbTransaction Transaction;
    public readonly string? LedgerName;
    public readonly string? DisplayName;
    public readonly string? Description;

    public RegisterLedgerCommand(DbTransaction Transaction, string? LedgerName, string? DisplayName, string? Description)
    {
        this.Transaction = Transaction;
        this.LedgerName = LedgerName;
        this.DisplayName = DisplayName;
        this.Description = Description;
    }
}

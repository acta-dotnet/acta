namespace Acta;

/// <summary>
/// The ledger as the deploy found it, null when the database had none, and as the deploy leaves it once it commits.
/// </summary>
internal sealed class RegisterLedgerResponse
{
    public readonly GetLedgerResponse? Existing;
    public readonly GetLedgerResponse Ledger;

    public RegisterLedgerResponse(GetLedgerResponse? Existing, GetLedgerResponse Ledger)
    {
        this.Existing = Existing;
        this.Ledger = Ledger;
    }
}

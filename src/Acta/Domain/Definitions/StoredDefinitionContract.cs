namespace Acta;

/// <summary>
/// One stored definition's identity, change-detection hash, status, contract columns, and effective policy. Read at
/// startup to drive the payload-contract drift check (Warn/Fail) and the registration write gate, and after
/// registration (plus on the reload tick) to overlay effective policy onto the worker's descriptors.
/// </summary>
internal sealed class StoredDefinitionContract
{
    public readonly string DefinitionName;
    public readonly DefinitionContract Contract;
    public readonly int DefinitionId;
    public readonly string DefinitionHash;
    public readonly DefinitionStatus Status;
    public readonly EffectiveJobPolicy Effective;

    public StoredDefinitionContract(
        string DefinitionName,
        DefinitionContract Contract,
        int DefinitionId,
        string DefinitionHash,
        DefinitionStatus Status,
        EffectiveJobPolicy Effective
    )
    {
        this.DefinitionName = DefinitionName;
        this.Contract = Contract;
        this.DefinitionId = DefinitionId;
        this.DefinitionHash = DefinitionHash;
        this.Status = Status;
        this.Effective = Effective;
    }
}

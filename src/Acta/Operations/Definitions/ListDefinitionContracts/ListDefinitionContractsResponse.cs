namespace Acta;

/// <summary>Every definition in a namespace with its stored contract and effective policy.</summary>
internal sealed class ListDefinitionContractsResponse
{
    public IReadOnlyList<StoredDefinitionContract> Contracts { get; init; }

    public ListDefinitionContractsResponse(IReadOnlyList<StoredDefinitionContract> Contracts)
    {
        this.Contracts = Contracts;
    }
}

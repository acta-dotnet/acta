namespace Acta;

/// <summary>The catalog id behind a definition's natural key.</summary>
internal sealed class GetDefinitionIdResponse
{
    public readonly int DefinitionId;

    public GetDefinitionIdResponse(int DefinitionId)
    {
        this.DefinitionId = DefinitionId;
    }
}

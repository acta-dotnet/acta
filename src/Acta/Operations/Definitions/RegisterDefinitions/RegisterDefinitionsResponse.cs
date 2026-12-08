namespace Acta;

/// <summary>
/// The definition id of every descriptor, by job name, with the names the registration added, the names whose stored
/// row it changed or made Active again, and the manifest each of those stored before the registration rewrote it.
/// </summary>
internal readonly struct RegisterDefinitionsResponse
{
    public readonly IReadOnlyDictionary<string, int> DefinitionIds;
    public readonly IReadOnlyList<string> Added;
    public readonly IReadOnlyList<string> Changed;
    public readonly IReadOnlyDictionary<string, string> PreviousManifests;

    public RegisterDefinitionsResponse(
        IReadOnlyDictionary<string, int> DefinitionIds,
        IReadOnlyList<string> Added,
        IReadOnlyList<string> Changed,
        IReadOnlyDictionary<string, string> PreviousManifests
    )
    {
        this.DefinitionIds = DefinitionIds;
        this.Added = Added;
        this.Changed = Changed;
        this.PreviousManifests = PreviousManifests;
    }
}

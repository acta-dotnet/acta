using System.Data.Common;

namespace Acta;

/// <summary>
/// The manifests a deploy compares the next build's names with: one read, kept apart from
/// <see cref="ListDefinitionContractsHandler"/>, which every worker makes at start and reload.
/// </summary>
internal sealed class ListDefinitionManifestsHandler(IDbSession session)
{
    public async Task<ListDefinitionManifestsResponse> HandleAsync(ListDefinitionManifestsQuery query, CancellationToken ct)
    {
        var read = DbProjectionResolver.Resolve<ListDefinitionManifestsRow>();
        // Inside a deploy's transaction the read sees the rows as that deploy found them, before its own write.
        var rows = query.Transaction is { } transaction
            ? await session.ExecuteInTransactionAsync(transaction, new StoreCommand("ListDefinitionManifests"), Bind, read, ct)
            : await session.QueryListAsync("ListDefinitionManifests", Bind, read, ct);
        return new ListDefinitionManifestsResponse(rows.ToDictionary(r => r.DefinitionName, r => r.Manifest, StringComparer.Ordinal));

        void Bind(DbCommand cmd)
        {
            cmd.Add(session.Dialect, ActaSchema.Definition.NamespaceId, query.NamespaceId);
            cmd.Add(session.Dialect, ActaSchema.Sql.DefinitionNamesJson, DbParams.JsonStringArray(query.DefinitionNames));
        }
    }
}

/// <summary>One stored definition's name and manifest.</summary>
[DbProjection(ByName = true)]
internal readonly struct ListDefinitionManifestsRow
{
    public readonly string DefinitionName;
    public readonly string Manifest;

    public ListDefinitionManifestsRow(string DefinitionName, string Manifest)
    {
        this.DefinitionName = DefinitionName;
        this.Manifest = Manifest;
    }
}

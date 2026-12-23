using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="JobsOperations.ListJobResultsAsync{TResult}"/>: the results several executions stored, in one read, so a
/// typed map reads its children's results without a round trip for each.
/// </summary>
internal sealed class ListJobResultsHandler(IDbSession session)
{
    /// <summary>
    /// The largest result the read answers, so that what one read carries is bounded by its executions and not by
    /// <see cref="JobsOptions.ResultCeilingBytes"/>.
    /// </summary>
    public const int MaxResultBytes = 32 * 1024;

    public Task<ListJobResultsResponse> HandleAsync(ListJobResultsQuery query, CancellationToken ct) =>
        session.QueryAsync(
            "ListJobResults",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Sql.ExecutionsJson, DbParams.JsonHeldExecutions(query.Executions));
                cmd.Add(session.Dialect, ActaSchema.Sql.MaxResultBytes, MaxResultBytes);
            },
            ReadAsync,
            ct
        );

    /// <summary>Every row of <paramref name="reader"/>; the dialect advances to each, since a row carries a stored payload.</summary>
    private async Task<ListJobResultsResponse> ReadAsync(DbDataReader reader, CancellationToken ct)
    {
        var read = DbProjectionResolver.Resolve<ListJobResultsItem>();
        var results = new List<ListJobResultsItem>();
        while (await session.Dialect.ReadPayloadRowAsync(reader, ct))
        {
            results.Add(read(reader));
        }
        return new ListJobResultsResponse(results);
    }
}

namespace Acta;

/// <summary><see cref="ISequences.ListAsync"/>: the application's sequences by name ascending, one keyset page at a time.</summary>
internal sealed class ListSequencesHandler(IDbSession session)
{
    public async Task<ListSequencesResponse> HandleAsync(ListSequencesQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var prefix = SequenceName.CanonicalizePrefix(query.NamePrefix);
        if (DbStepContext.Running is { } step)
        {
            throw new InvalidOperationException(
                $"A list of sequences inside the database step '{step.Name}' runs on another connection, and could wait without "
                    + "end for a number the step has taken. List them outside the step."
            );
        }

        var paging = Paging.Start(
            "ListSequences",
            "sequence_name asc",
            [CursorKeyKind.Text],
            query.Cursor,
            query.PageSize,
            [("prefix", prefix)]
        );

        var (rows, total) = await session.QueryPageAsync(
            "ListSequences",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Sql.SequenceNamePrefix, prefix);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorSequenceName, (string?)paging.After?[0]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
            },
            static reader => new ListSequencesItem(reader.GetString(0), reader.GetInt64(1)),
            ct
        );
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static item => [item.Name]);
        return new ListSequencesResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}

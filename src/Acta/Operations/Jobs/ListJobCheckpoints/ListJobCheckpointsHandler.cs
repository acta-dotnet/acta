using System.Globalization;

namespace Acta;

/// <summary><see cref="IJobs.ListCheckpointsAsync"/>: resolves the lookup, then one keyset page of the job's checkpoints.</summary>
internal sealed class ListJobCheckpointsHandler(GetJobIdHandler getJobId, IDbSession session)
{
    public async Task<ListJobCheckpointsResponse> HandleAsync(ListJobCheckpointsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // A job that is not there, or was purged between pages, has no checkpoints: answered before the cursor is read.
        if ((await getJobId.HandleAsync(new GetJobIdQuery(query.Job), ct))?.JobId is not { } id)
        {
            return new ListJobCheckpointsResponse(
                [],
                null,
                false,
                JobsQueryLimits.NormalizePageSize(query.PageSize),
                query.IncludeTotal ? 0 : null
            );
        }

        var paging = Paging.Start(
            "ListJobCheckpoints",
            "kind asc, name asc",
            [CursorKeyKind.Int, CursorKeyKind.Text],
            query.Cursor,
            query.PageSize,
            [("job", id.ToString(CultureInfo.InvariantCulture))]
        );
        var (rows, total) = await session.QueryPageAsync(
            "ListJobCheckpoints",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, id);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorCheckpointKind, (int?)paging.After?[0]);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorCheckpointName, (string?)paging.After?[1]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
            },
            DbProjectionResolver.Resolve<ListJobCheckpointsRow>(),
            ct
        );
        var (page, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static row =>
            [(int)row.KindId, row.CheckpointName]
        );
        return new ListJobCheckpointsResponse([.. page.Select(static row => row.ToItem())], nextCursor, hasMore, pageSize, totalCount);
    }
}

/// <summary>
/// Flat <c>checkpoints</c> row for the job read surface, in SELECT order. <see cref="KindId"/> stays the stored byte
/// because it is the cursor's key: a kind this build does not know decodes to id 0, and a cursor built from that would
/// read the same rows again.
/// </summary>
[DbProjection]
internal sealed class ListJobCheckpointsRow
{
    public readonly byte KindId;
    public readonly string CheckpointName;
    public readonly CheckpointStatusCode? Status;
    public readonly DateTime? DueAtUtc;
    public readonly byte ValueFormatId;
    public readonly long? ValueByteLength;
    public readonly DateTime CreatedAtUtc;
    public readonly DateTime ModifiedAtUtc;
    public readonly long? ExecutionNumber;

    public ListJobCheckpointsRow(
        byte KindId,
        string CheckpointName,
        CheckpointStatusCode? Status,
        DateTime? DueAtUtc,
        byte ValueFormatId,
        long? ValueByteLength,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long? ExecutionNumber
    )
    {
        this.KindId = KindId;
        this.CheckpointName = CheckpointName;
        this.Status = Status;
        this.DueAtUtc = DueAtUtc;
        this.ValueFormatId = ValueFormatId;
        this.ValueByteLength = ValueByteLength;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.ExecutionNumber = ExecutionNumber;
    }

    public ListJobCheckpointsItem ToItem() =>
        new(
            CheckpointKindCode.FromId(KindId),
            CheckpointName,
            Status,
            DueAtUtc,
            ValueFormatId,
            ValueByteLength,
            CreatedAtUtc,
            ModifiedAtUtc,
            ExecutionNumber
        );
}

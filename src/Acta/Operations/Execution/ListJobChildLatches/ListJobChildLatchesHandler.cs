namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.ListJobChildLatchesAsync"/>: reads every settled child-outcome latch of a parent job
/// under the attempt's execution fence in one primary-key seek so a group wait resolves landed children without N
/// <c>wait_job_signal</c> round-trips while still refusing superseded attempts.
/// </summary>
internal sealed class ListJobChildLatchesHandler(IDbSession session)
{
    public async Task<ListJobChildLatchesResponse> HandleAsync(ListJobChildLatchesQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "ListJobChildLatches",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.JobId, query.Fence.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, query.Fence.ExecutionNumber);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, query.Fence.WorkerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.LatchNamesJson, DbParams.JsonStringArray(query.Names));
            },
            static reader =>
                reader.IsDBNull(0)
                    ? null
                    : new ListJobChildLatchesItem(
                        reader.GetString(0),
                        DbCellCoercion.GetByteFromNumeric(reader, 1),
                        reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2)
                    ),
            ct
        );
        if (rows.Count == 0)
        {
            throw new ExecutionFencedException("list_job_child_latches: the job is no longer executing this attempt.");
        }

        if (rows.Count == 1 && rows[0] is null)
        {
            return new ListJobChildLatchesResponse([]);
        }

        var items = new ListJobChildLatchesItem[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            items[i] = rows[i]!;
        }
        return new ListJobChildLatchesResponse(items);
    }
}

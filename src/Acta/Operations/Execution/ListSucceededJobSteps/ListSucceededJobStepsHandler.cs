namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.ListSucceededJobStepsAsync"/>: reads every succeeded step of a job under the
/// attempt's execution fence in one primary-key seek so a replayed attempt resolves completed steps without one
/// <c>start_job_step</c> round-trip per step while still refusing superseded attempts.
/// </summary>
internal sealed class ListSucceededJobStepsHandler(IDbSession session)
{
    public async Task<ListSucceededJobStepsResponse> HandleAsync(ListSucceededJobStepsQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "ListSucceededJobSteps",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.JobId, query.Fence.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, query.Fence.ExecutionNumber);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, query.Fence.WorkerId);
            },
            static reader =>
                reader.IsDBNull(0)
                    ? null
                    : new ListSucceededJobStepsItem(
                        reader.GetString(0),
                        DbCellCoercion.GetByteFromNumeric(reader, 1),
                        reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2)
                    ),
            ct
        );
        if (rows.Count == 0)
        {
            throw new ExecutionFencedException("list_succeeded_job_steps: the job is no longer executing this attempt.");
        }

        if (rows.Count == 1 && rows[0] is null)
        {
            return new ListSucceededJobStepsResponse([]);
        }

        var items = new ListSucceededJobStepsItem[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            items[i] = rows[i]!;
        }
        return new ListSucceededJobStepsResponse(items);
    }
}

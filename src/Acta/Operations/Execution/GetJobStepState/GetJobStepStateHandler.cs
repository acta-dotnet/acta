namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.GetJobStepStateAsync"/>: one read of every step row of a job and of its reset count,
/// under the attempt's execution fence, so a later execution answers its recorded steps with no round trip per step and
/// makes each step's key from the count, and a superseded attempt is refused.
/// </summary>
internal sealed class GetJobStepStateHandler(IDbSession session)
{
    public async Task<GetJobStepStateResponse> HandleAsync(GetJobStepStateQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "GetJobStepState",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.JobId, query.Fence.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, query.Fence.ExecutionNumber);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, query.Fence.WorkerId);
            },
            static reader =>
                (
                    Step: reader.IsDBNull(0)
                        ? null
                        : new GetJobStepStateStep(
                            reader.GetString(0),
                            (StepStatusCode)DbCellCoercion.GetByteFromNumeric(reader, 1),
                            DbCellCoercion.GetByteFromNumeric(reader, 2),
                            reader.IsDBNull(3) ? null : (byte[])reader.GetValue(3)
                        ),
                    ResetCount: reader.GetInt64(4)
                ),
            ct
        );
        if (rows.Count == 0)
        {
            throw new ExecutionFencedException("get_job_step_state: the job is no longer executing this attempt.");
        }

        var resetCount = rows[0].ResetCount;
        if (rows.Count == 1 && rows[0].Step is null)
        {
            return new GetJobStepStateResponse([], resetCount);
        }

        var items = new GetJobStepStateStep[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            items[i] = rows[i].Step!;
        }
        return new GetJobStepStateResponse(items, resetCount);
    }
}

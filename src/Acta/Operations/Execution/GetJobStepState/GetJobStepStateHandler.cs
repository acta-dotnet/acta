using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.GetJobStepStateAsync"/>: one read of every step row of a job and of its reset count,
/// under the attempt's execution fence, so a later execution answers the recorded steps whose results the read kept with
/// no round trip for each and records a step it runs under the count, and a superseded attempt is refused.
/// </summary>
internal sealed class GetJobStepStateHandler(IDbSession session)
{
    public async Task<GetJobStepStateResponse> HandleAsync(GetJobStepStateQuery query, CancellationToken ct) =>
        await session.QueryAsync(
            "GetJobStepState",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.JobId, query.Fence.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, query.Fence.ExecutionNumber);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, query.Fence.WorkerId);
            },
            (reader, token) => ReadAsync(reader, session.Dialect, query.MaxResultBytes, token),
            ct
        ) ?? throw new ExecutionFencedException("get_job_step_state: the job is no longer executing this attempt.");

    /// <summary>
    /// The rows of <paramref name="reader"/> as a response, or null when it has none. A succeeded step is kept with its
    /// result while the results kept so far and its own stay within <paramref name="maxResultBytes"/>, in the order the
    /// rows come, so one that does not fit is left out and a later, smaller one may still be kept.
    /// </summary>
    private static async Task<GetJobStepStateResponse?> ReadAsync(
        DbDataReader reader,
        ISqlDialect dialect,
        long maxResultBytes,
        CancellationToken ct
    )
    {
        long? resetCount = null;
        var steps = new List<GetJobStepStateStep>();
        var stored = new List<string>();
        long keptBytes = 0;
        while (await dialect.ReadPayloadRowAsync(reader, ct))
        {
            resetCount = reader.GetInt64(4);
            // A row without a step name is the one row of a job that has no step row.
            if (reader.IsDBNull(0))
            {
                continue;
            }

            var name = reader.GetString(0);
            var succeeded = (StepStatus)DbCellCoercion.GetByteFromNumeric(reader, 1) == StepStatus.Succeeded;
            // The length is asked before the bytes, so this read never holds a result it leaves out. Microsoft.Data.Sqlite
            // answers it only for a column read straight from a table.
            var hasResult = !reader.IsDBNull(3);
            var bytes = hasResult ? reader.GetBytes(3, 0, null, 0, 0) : 0;
            if (succeeded && keptBytes + bytes <= maxResultBytes)
            {
                keptBytes += bytes;
                steps.Add(new(name, DbCellCoercion.GetByteFromNumeric(reader, 2), hasResult ? (byte[])reader.GetValue(3) : null));
            }
            else
            {
                stored.Add(name);
            }
        }

        return resetCount is { } count ? new(steps, stored, count) : null;
    }
}

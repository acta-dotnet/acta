using System.Globalization;

namespace Acta;

/// <summary><see cref="IJobs.ListStepsAsync"/>: resolves the lookup, then one keyset page of the job's steps, newest first.</summary>
internal sealed class ListJobStepsHandler(GetJobIdHandler getJobId, IDbSession session)
{
    public async Task<ListJobStepsResponse> HandleAsync(ListJobStepsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // A job that is not there, or was purged between pages, has no steps: answered before the cursor is read.
        if ((await getJobId.HandleAsync(new GetJobIdQuery(query.Job), ct))?.JobId is not { } id)
        {
            return new ListJobStepsResponse(
                [],
                null,
                false,
                JobsQueryLimits.NormalizePageSize(query.PageSize),
                query.IncludeTotal ? 0 : null
            );
        }

        var paging = Paging.Start(
            "ListJobSteps",
            "created_at_utc desc, step_name desc",
            [CursorKeyKind.Utc, CursorKeyKind.Text],
            query.Cursor,
            query.PageSize,
            [("job", id.ToString(CultureInfo.InvariantCulture))]
        );
        var (rows, total) = await session.QueryPageAsync(
            "ListJobSteps",
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Step.JobId, id));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorCreatedAtUtc, (DateTime?)paging.After?[0]));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorStepName, (string?)paging.After?[1]));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.PageTake, paging.Fetch));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null)
                );
            },
            DbProjectionResolver.Resolve<ListJobStepsRow>(session.LedgerName),
            ct
        );
        var (page, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static row => [row.CreatedAtUtc, row.Name]);
        return new ListJobStepsResponse([.. page.Select(static row => row.ToItem())], nextCursor, hasMore, pageSize, totalCount);
    }
}

/// <summary>Flat <c>steps</c> row for the job read surface, in SELECT order, with the ref of the job the step belongs to.</summary>
[DbProjection]
internal sealed record ListJobStepsRow(
    string Name,
    StepStatusCode Status,
    string? FailureMessage,
    DateTime CreatedAtUtc,
    DateTime ModifiedAtUtc,
    long StartedExecutionNumber,
    long? RecordedExecutionNumber,
    JobRef JobRef
)
{
    public ListJobStepsItem ToItem() =>
        new(
            Name,
            Status,
            FailureMessage,
            CreatedAtUtc,
            ModifiedAtUtc,
            StartedExecutionNumber,
            RecordedExecutionNumber,
            new StepContext(Name, JobRef, StartedExecutionNumber).IdempotencyKey
        );
}

namespace Acta;

/// <summary>
/// One pass of a retire: cancels at most the command's pass size of a retired definition's parked jobs, the lowest ids
/// after the command's cursor, in one transaction that hands their lanes on, then wakes what the pass left waiting: a
/// completion wake per cancelled job, and the child latch of every cancelled job that has a parent.
/// </summary>
internal sealed class CancelDefinitionJobsHandler(IDbSession session, WorkerWakeupPublisher wakeupPublisher, SignalsOperations signals)
{
    public async Task<CancelDefinitionJobsResponse> HandleAsync(CancelDefinitionJobsCommand command, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.PassSize);
        var rows = await session.ExecuteAsync(
            new StoreCommand("CancelDefinitionJobs"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.DefinitionId, command.DefinitionId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.RetirePassAfterJobId, command.AfterJobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.RetirePassSize, command.PassSize));
                cmd.AddEventFields(
                    session.Dialect,
                    command.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
                    JobControlActor.Operator(command.Actor),
                    EventDetails.Write(("reason", EventReason.DefinitionRetired))
                );
            },
            DbProjectionResolver.Resolve<CancelDefinitionJobsRow>(),
            ct
        );
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("CancelDefinitionJobs returned no row; its SQL must answer at least one.");
        }

        // The cancelled jobs are the rows that carry a job id.
        var released = false;
        foreach (var row in rows)
        {
            if (row.JobId is not { } jobId)
            {
                continue;
            }

            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.JobCompletion(jobId), WorkerWakeupReason.JobFinished, ct);
            if (
                row is { ParentJobId: { } parent, JobRef: { } jobRef }
                && await RaiseChildLatch.Run(signals, jobRef, parent, JobStatusCode.Cancelled, ct)
            )
            {
                released = true;
            }
        }

        await JobControl.WakeWorkersIfAsync(wakeupPublisher, released || rows[0].LanePromoted, ct);

        return new CancelDefinitionJobsResponse(rows[0].NextAfterJobId);
    }
}

/// <summary>
/// One row of a pass's single result set: where the next pass reads on from and whether the pass promoted a lane member,
/// both repeated on every row, plus one cancelled job's id, its parent and its ref. <c>JobId</c> is null on the single row
/// a pass that cancelled nothing returns.
/// </summary>
[DbProjection(ByName = true)]
internal readonly record struct CancelDefinitionJobsRow(
    long? NextAfterJobId,
    long? JobId,
    long? ParentJobId,
    Guid? JobRef,
    bool LanePromoted
);

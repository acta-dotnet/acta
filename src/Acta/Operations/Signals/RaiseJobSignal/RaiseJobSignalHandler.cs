using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// The operator raise behind <c>IJobs.RaiseSignalAsync</c>: canonicalizes the name, caps the payload, resolves
/// the job, raises the signal as the operator, and wakes the workers when the raise released the job to Ready.
/// </summary>
internal sealed class RaiseJobSignalHandler(
    IDbSession session,
    GetJobIdHandler getJobId,
    ListJobCheckpointsHandler listJobCheckpoints,
    WorkerWakeupPublisher wakeup,
    IOptions<JobsOptions> options
)
{
    private readonly int _maxInlinePayloadBytes = options.Value.Advanced.MaxInlinePayloadBytes;

    public async Task<RaiseJobSignalResponse> HandleAsync(RaiseJobSignalCommand command, CancellationToken ct)
    {
        var name = NameSyntax.CanonicalizeDataName(command.Name, "name", NameSyntax.ExtendedMaxLength, reserveSystem: true);
        var value = command.Value;
        if (value.Data.Length > _maxInlinePayloadBytes)
        {
            throw new PayloadTooLargeException($"signal '{name}' value", value.Data.Length, _maxInlinePayloadBytes);
        }

        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new RaiseJobSignalResponse(0, ControlAction.NotFound, null);
        }

        var input = new JobControlInput(
            JobControlActor.Operator(command.Actor),
            EventReason.SignalReleased,
            $"Signal '{name}' raised.",
            Signal: name
        );
        var response = await RaiseCheckpointAsync(
            new RaiseJobSignalCheckpoint(
                jobId,
                CheckpointKind.Signal,
                name,
                value.Format.Id,
                value.IsNone ? null : value.Data.ToArray(),
                input
            ),
            ct
        );
        await JobControl.WakeIfReadyAsync(wakeup, response.Action, response.Status, ct);
        return response.Action == ControlAction.Rejected
            ? new RaiseJobSignalResponse(
                response.JobId,
                response.Action,
                response.Status,
                await RejectionReasonAsync(jobId, name, response.Status, ct)
            )
            : response;
    }

    /// <summary>
    /// Why a raise was rejected, read after it on that rare path: the job had finished, or the signal held another value,
    /// or its wait had expired, settled or still pending past its deadline. Null when the signal is gone by the read.
    /// </summary>
    private async Task<string?> RejectionReasonAsync(long jobId, string name, JobStatus? status, CancellationToken ct)
    {
        if (status is { } finished && finished.IsFinished)
        {
            return SignalRejectionReasons.JobFinished;
        }

        for (string? cursor = null; ; )
        {
            var page = await listJobCheckpoints.HandleAsync(new ListJobCheckpointsQuery(JobLookup.ById(jobId), 100, cursor), ct);
            if (page.Items.FirstOrDefault(c => c.Kind == CheckpointKind.Signal && c.Name == name) is { } signal)
            {
                return signal.Status == CheckpointStatus.Set ? SignalRejectionReasons.ValueDiffers : SignalRejectionReasons.WaitExpired;
            }

            if (!page.HasMore)
            {
                return null;
            }
            cursor = page.NextCursor;
        }
    }

    /// <summary><see cref="SignalsOperations.RaiseJobSignalAsync"/>: one routine call for any checkpoint kind, the operator's raise among them.</summary>
    internal async Task<RaiseJobSignalResponse> RaiseCheckpointAsync(RaiseJobSignalCheckpoint raise, CancellationToken ct)
    {
        var row = await session.ExecuteOneAsync(
            new StoreCommand("RaiseJobSignal"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, raise.JobId);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointKindCode, raise.Kind);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, raise.Name);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.ValueFormatId, raise.ValueFormatId);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.Value, raise.Value);
                JobControl.BindEvent(cmd, session.Dialect, raise.Input);
                cmd.Add(session.Dialect, ActaSchema.Sql.ChildJobRef, raise.ChildJobRef);
                cmd.Add(session.Dialect, ActaSchema.Sql.ChildStatus, (byte?)raise.ChildStatus);
            },
            DbProjectionResolver.Resolve<RaiseJobSignalRow>(),
            ct
        );
        return new RaiseJobSignalResponse(raise.JobId, row.Action, row.Status);
    }
}

/// <summary>The (action, status_code) row a raise answers; it carries no version.</summary>
[DbProjection]
internal sealed class RaiseJobSignalRow
{
    public readonly ControlAction Action;
    public readonly JobStatus? Status;

    public RaiseJobSignalRow(ControlAction Action, JobStatus? Status)
    {
        this.Action = Action;
        this.Status = Status;
    }
}

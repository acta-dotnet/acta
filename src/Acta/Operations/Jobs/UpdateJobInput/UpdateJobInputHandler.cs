using Microsoft.Extensions.Options;

namespace Acta;

/// <summary><see cref="IJobs.UpdateInputAsync"/>: caps the payload, then replaces the input of a job that is not in flight, compare-and-set when an expected version is given.</summary>
internal sealed class UpdateJobInputHandler(GetJobIdHandler getJobId, IDbSession session, IOptions<JobsOptions> options)
{
    private readonly int _maxInlinePayloadBytes = options.Value.Advanced.MaxInlinePayloadBytes;

    public async Task<UpdateJobInputResponse> HandleAsync(UpdateJobInputCommand command, CancellationToken ct)
    {
        var input = command.Input;
        // A job stored without an input takes none afterwards, so this update would be its last.
        if (input.IsNone)
        {
            throw new ArgumentException(
                "An input update needs a payload: JobPayload.None would leave the job with no input.",
                nameof(command)
            );
        }

        if (input.Data.Length > _maxInlinePayloadBytes)
        {
            throw new PayloadTooLargeException("update input", input.Data.Length, _maxInlinePayloadBytes);
        }

        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new UpdateJobInputResponse(0, ControlAction.NotFound, null, null);
        }

        var control = JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("UpdateJobInput"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.Job.InputFormatId, input.Format.Id);
                cmd.Add(session.Dialect, ActaSchema.Job.Input, input.IsNone ? null : input.Data.ToArray());
                JobControl.BindEvent(cmd, session.Dialect, control);
                JobControl.BindExpectedVersion(cmd, session.Dialect, control);
            },
            DbProjectionResolver.Resolve<UpdateJobInputRow>(),
            ct
        );
        return new UpdateJobInputResponse(jobId, row.Action, row.Status, row.Version);
    }
}

/// <summary>The (action, status_code, version) row an input update answers.</summary>
[DbProjection]
internal sealed class UpdateJobInputRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;

    public UpdateJobInputRow(ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}

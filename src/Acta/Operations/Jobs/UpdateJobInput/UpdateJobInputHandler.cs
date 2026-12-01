using Microsoft.Extensions.Options;

namespace Acta;

/// <summary><see cref="IJobs.UpdateInputAsync"/>: caps the payload, then replaces the input of a job that is not in flight, compare-and-set when an expected version is given.</summary>
internal sealed class UpdateJobInputHandler(GetJobIdHandler getJobId, IDbSession session, IOptions<JobsOptions> options)
{
    private readonly int _maxInlinePayloadBytes = options.Value.MaxInlinePayloadBytes;

    public async Task<UpdateJobInputResponse> HandleAsync(UpdateJobInputCommand command, CancellationToken ct)
    {
        var input = command.Input;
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
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.JobId, jobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.InputFormatId, input.Format.Id));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.Input, input.IsNone ? null : input.Data.ToArray()));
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
internal sealed record UpdateJobInputRow(ControlAction Action, JobStatusCode? Status, long? Version);

namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.RecordJobNoteAsync"/>: one statement, which inserts nothing unless the attempt still
/// holds the job, and nothing inserted is a refusal.
/// </summary>
internal sealed class RecordJobNoteHandler(IDbSession session)
{
    public Task HandleAsync(RecordJobNoteCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("RecordJobNote"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.JobId, command.Fence.JobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.ExecutionNumber, command.Fence.ExecutionNumber));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.WorkerId, command.Fence.WorkerId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.EventMessage, command.Message));
                // Format id 0 with a NULL body is the "no details" encoding ck_events_details_pair expects.
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.DetailsFormatId, command.Detail?.Format.Id ?? (byte)0));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.Details, command.Detail?.Data.ToArray()));
            },
            static reader =>
                reader.GetInt32(0) == 1
                    ? true
                    : throw new ExecutionFencedException("record_job_note: the job is no longer executing this attempt."),
            ct
        );
}

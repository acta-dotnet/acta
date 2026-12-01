namespace Acta;

/// <summary><see cref="OutboxOperations.ConsumeOutboxSignalAsync"/>: one delete of the command read, with its evidence event.</summary>
internal sealed class ConsumeOutboxSignalHandler(IDbSession session)
{
    public async Task<ConsumeOutboxSignalResponse> HandleAsync(ConsumeOutboxSignalCommand command, CancellationToken ct)
    {
        var row = await session.ExecuteSingleAsync(
            new StoreCommand("ConsumeOutboxSignal"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.JobId, command.JobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointName, command.Name));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.Value, command.Value));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Event.EventCode, command.EventCode));
                // Written as stored: ParkOutboxSignalHandler.ParkAsync validated the actor.
                cmd.AddEventFields(session.Dialect, command.ReasonMessage, command.Actor, null);
            },
            DbProjectionResolver.Resolve<ConsumeOutboxSignalRow>(),
            ct
        );
        return new ConsumeOutboxSignalResponse(row is { Consumed: > 0 });
    }
}

/// <summary>The consume outcome projection: how many rows the delete removed (0 or 1).</summary>
[DbProjection]
internal sealed record ConsumeOutboxSignalRow(long Consumed);

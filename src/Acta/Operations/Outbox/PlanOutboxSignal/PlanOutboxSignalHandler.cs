namespace Acta;

/// <summary><see cref="OutboxOperations.PlanOutboxSignalAsync"/>: one rewrite matched by the command's stored value.</summary>
internal sealed class PlanOutboxSignalHandler(IDbSession session)
{
    public async Task<PlanOutboxSignalResponse> HandleAsync(PlanOutboxSignalCommand command, CancellationToken ct)
    {
        var row = await session.ExecuteSingleAsync(
            new StoreCommand("PlanOutboxSignal"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, command.JobId);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, command.Name);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.Value, command.Value);
                cmd.Add(session.Dialect, ActaSchema.Sql.PlannedValue, command.PlannedValue);
            },
            DbProjectionResolver.Resolve<PlanOutboxSignalRow>(),
            ct
        );
        return new PlanOutboxSignalResponse(row is { Planned: > 0 });
    }
}

/// <summary>The plan outcome projection: how many rows the rewrite changed (0 or 1).</summary>
[DbProjection]
internal sealed class PlanOutboxSignalRow
{
    public readonly long Planned;

    public PlanOutboxSignalRow(long Planned)
    {
        this.Planned = Planned;
    }
}

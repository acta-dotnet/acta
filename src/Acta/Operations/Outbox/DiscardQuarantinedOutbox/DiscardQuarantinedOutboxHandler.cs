namespace Acta;

/// <summary><see cref="OutboxOperations.Source.DiscardQuarantinedAsync"/>: one statement answering the ids it discarded.</summary>
internal sealed class DiscardQuarantinedOutboxHandler(IDbSession session)
{
    public async Task<DiscardQuarantinedOutboxResponse> HandleAsync(DiscardQuarantinedOutboxCommand command, CancellationToken ct)
    {
        var affected = await session.ExecuteAsync(
            new StoreCommand("DiscardQuarantinedOutbox"),
            cmd => cmd.Add(session.Dialect, OutboxSchema.Sql.JobRefsOptional, OutboxJson.OptionalIdArray(command.JobRefs)),
            DbProjectionResolver.Resolve<DiscardQuarantinedOutboxRow>(),
            ct
        );
        return new DiscardQuarantinedOutboxResponse([.. affected.Select(static row => row.JobRef)]);
    }
}

/// <summary>The id of one row the discard deleted, returned by the same statement.</summary>
[DbProjection]
internal sealed class DiscardQuarantinedOutboxRow
{
    public readonly Guid JobRef;

    public DiscardQuarantinedOutboxRow(Guid JobRef)
    {
        this.JobRef = JobRef;
    }
}

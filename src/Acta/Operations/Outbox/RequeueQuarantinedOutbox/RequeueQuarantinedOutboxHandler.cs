namespace Acta;

/// <summary><see cref="OutboxOperations.Source.RequeueQuarantinedAsync"/>: one statement answering the ids it requeued.</summary>
internal sealed class RequeueQuarantinedOutboxHandler(IDbSession session)
{
    public async Task<RequeueQuarantinedOutboxResponse> HandleAsync(RequeueQuarantinedOutboxCommand command, CancellationToken ct)
    {
        var affected = await session.ExecuteAsync(
            new StoreCommand("RequeueQuarantinedOutbox"),
            cmd =>
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(OutboxSchema.Sql.JobRefsOptional, OutboxJson.OptionalIdArray(command.JobRefs))
                ),
            DbProjectionResolver.Resolve<RequeueQuarantinedOutboxRow>(),
            ct
        );
        return new RequeueQuarantinedOutboxResponse([.. affected.Select(static row => row.JobRef)]);
    }
}

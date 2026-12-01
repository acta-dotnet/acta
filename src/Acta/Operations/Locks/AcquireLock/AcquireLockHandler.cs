namespace Acta;

/// <summary>
/// Takes a lock, stealing it when the current hold has expired, and stamps a hold token minted here, so
/// the SQL needs no per-dialect uuid generation and success is a plain row count.
/// </summary>
internal sealed class AcquireLockHandler(IDbSession session)
{
    public async Task<AcquireLockResponse> HandleAsync(AcquireLockCommand command, CancellationToken ct)
    {
        var holdToken = Guid.NewGuid();
        var rows = await session.ExecuteAsync(
            new StoreCommand("AcquireLock"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.LockKey, command.Key));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.JobId, command.OwnerJobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeaseTtlSeconds, (int)command.Ttl.TotalSeconds));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.HoldToken, holdToken));
            },
            static _ => true,
            ct
        );
        return new AcquireLockResponse(rows.Count > 0 ? new LockToken(LockKindCode.Lock, command.Key, 0, holdToken) : null);
    }
}

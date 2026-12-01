namespace Acta;

/// <summary>Gives back a held lock, guarded by its hold token.</summary>
internal sealed class ReleaseLockHandler(IDbSession session)
{
    public async Task<ReleaseLockResponse> HandleAsync(ReleaseLockCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("ReleaseLock"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.LockKindCode, command.Token.Kind));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.LockKey, command.Token.Key));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.Slot, command.Token.Slot));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.HoldToken, command.Token.HoldToken));
            },
            static _ => true,
            ct
        );
        return new ReleaseLockResponse(rows.Count > 0);
    }
}

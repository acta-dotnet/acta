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
        var rows = await ExecutionFencedException.TranslateAsync(
            session.ExecuteAsync(
                new StoreCommand("AcquireLock"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Lock.NamespaceId, command.NamespaceId);
                    cmd.Add(session.Dialect, ActaSchema.Lock.LockKey, command.Key);
                    cmd.Add(session.Dialect, ActaSchema.Lock.JobId, command.OwnerJobId);
                    cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, (int)command.Ttl.TotalSeconds);
                    cmd.Add(session.Dialect, ActaSchema.Lock.HoldToken, holdToken);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence?.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence?.WorkerId);
                },
                static reader => reader.GetDateTimeUtc(1),
                ct
            )
        );
        return rows.Count > 0
            ? new AcquireLockResponse(
                new LockToken(LockKind.Lock, command.Key, 0, holdToken),
                (rows[0] - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond
            )
            : default;
    }
}

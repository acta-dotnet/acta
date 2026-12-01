namespace Acta;

/// <summary>
/// Takes the first free slot of a counted key in one round trip whatever the limit: the SQL enumerates
/// the slots and inserts the first free one. It answers no row when every slot is held, and a null slot when a
/// racer took the free slot first.
/// </summary>
internal sealed class AcquireLockSlotHandler(IDbSession session)
{
    public async Task<AcquireLockSlotResponse> HandleAsync(AcquireLockSlotCommand command, CancellationToken ct)
    {
        // A limit counts the holders that may run at once, so it is at least one; below that it names no slot,
        // and the dialects' slot enumerations would answer it differently.
        ArgumentOutOfRangeException.ThrowIfLessThan(command.Limit, 1, "limit");
        var holdToken = Guid.NewGuid();
        var rows = await session.ExecuteAsync(
            new StoreCommand("AcquireLockSlot"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.LockKey, command.Key));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LockSlotCount, command.Limit));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.JobId, command.OwnerJobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeaseTtlSeconds, (int)command.Ttl.TotalSeconds));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.HoldToken, holdToken));
            },
            // The SQL picks the slot, so the taken slot comes back; extend and release then work on it like any other lock.
            static reader =>
                reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0),
            ct
        );
        return rows switch
        {
            [{ } slot] => new AcquireLockSlotResponse(
                new LockToken(LockKindCode.Concurrency, command.Key, slot, holdToken),
                LostRace: false
            ),
            [null] => new AcquireLockSlotResponse(null, LostRace: true),
            _ => new AcquireLockSlotResponse(null, LostRace: false),
        };
    }
}

using System.Globalization;

namespace Acta;

/// <summary>
/// Asks a rate meter for a start in one round trip, the only lock operation that writes rows nobody
/// holds: the meter and the job's turn.
/// </summary>
internal sealed class ReserveRateHandler(IDbSession session)
{
    public async Task<ReserveRateResponse> HandleAsync(ReserveRateCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("ReserveRate"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.LockKey, command.RateName));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.JobId, command.JobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.RateIntervalMilliseconds, command.IntervalMilliseconds));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.RateBurst, command.Burst));
                // The grace outlasts any lease, so a live job keeps a turn it is coming back for.
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.RateGraceSeconds, command.GraceSeconds));
                // The meter's rows are bookkeeping, never holds, and Guid.Empty is the sentinel that says
                // so. Minted here like every other hold token, so the SQL stays free of per-dialect uuid
                // literals and each provider binds it in its own wire form.
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Lock.HoldToken, Guid.Empty));
            },
            // The routine answers (resume_at_utc, admitted, wait_ms), so the response is built by position.
            static reader => new ReserveRateResponse(
                Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture),
                reader.GetDateTimeUtc(0),
                Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)
            ),
            ct
        );
        return rows[0];
    }
}

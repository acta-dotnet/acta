using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Stages one <c>events</c> row for a spec that needs the input a writer would leave. The test insert leaves every
/// server-defaulted column at its default, so the details pair and a chosen stamp are written by updates after it.
/// </summary>
internal static class StagedEvents
{
    public static async Task<long> InsertAsync(
        IDbSession db,
        EventEntity row,
        byte[]? details,
        CancellationToken ct,
        DateTime? createdAtUtc = null
    )
    {
        var id = await db.From<EventEntity>().InsertAsync<long>(row, ct);

        // A staged row names no worker, so (0, id) is its key.
        if (details is not null)
        {
            var formatId = EventDetails.FormatId(details);
            Assert.Equal(
                1,
                await db.From<EventEntity>()
                    .Where(e => e.WorkerId == 0 && e.Id == id)
                    .UpdateOnlyAsync(() => new EventEntity { DetailsFormatId = formatId, Details = details }, ct)
            );
        }

        if (createdAtUtc is { } stamp)
        {
            Assert.Equal(
                1,
                await db.From<EventEntity>()
                    .Where(e => e.WorkerId == 0 && e.Id == id)
                    .UpdateOnlyAsync(() => new EventEntity { CreatedAtUtc = stamp }, ct)
            );
        }

        return id;
    }

    /// <summary>
    /// Rewrites events given in the order they were written so the later one was written, the lower its id, as a server
    /// whose ids follow no commit order may hand them out. Each event's content moves to its new id, stamped with the
    /// instant at its own index in <paramref name="stampsUtc"/>, so a rule that reads id order as write order reads them
    /// backwards.
    /// </summary>
    public static async Task ReverseIdsAsync(
        IDbSession db,
        IReadOnlyList<EventEntity> written,
        IReadOnlyList<DateTime> stampsUtc,
        CancellationToken ct
    )
    {
        var keys = written.Select(e => (e.WorkerId, e.Id)).OrderByDescending(k => k.Id).ToList();
        for (var i = 0; i < written.Count; i++)
        {
            var (workerId, id) = keys[i];
            var (code, execution, message, actor, formatId, details) = (
                written[i].EventCode,
                written[i].ExecutionNumber,
                written[i].EventMessage,
                written[i].Actor,
                written[i].DetailsFormatId,
                written[i].Details
            );
            var (durationMs, waitMs) = (written[i].DurationMs, written[i].WaitMs);
            var stamp = DateTime.SpecifyKind(stampsUtc[i], DateTimeKind.Utc);
            Assert.Equal(
                1,
                await db.From<EventEntity>()
                    .Where(e => e.WorkerId == workerId && e.Id == id)
                    .UpdateOnlyAsync(
                        () =>
                            new EventEntity
                            {
                                EventCode = code,
                                ExecutionNumber = execution,
                                EventMessage = message,
                                Actor = actor,
                                DetailsFormatId = formatId,
                                Details = details,
                                DurationMs = durationMs,
                                WaitMs = waitMs,
                                CreatedAtUtc = stamp,
                            },
                        ct
                    )
            );
        }
    }
}

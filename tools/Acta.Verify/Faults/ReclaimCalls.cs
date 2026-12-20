using System.Text.Json;

namespace Acta.Verify;

/// <summary>
/// One reclaim call that returned, as the worker that made it reported it: the row it read on past, the stuck jobs it
/// settled, the lanes it repaired, and the row it answered to read on past next, none from the call that ends a pass.
/// </summary>
public sealed record ReclaimCall(int AfterWorkerId, long AfterJobId, int Reclaimed, int RepairedLanes, int? NextWorkerId, long? NextJobId)
{
    private const string Mark = "ACTA_VERIFY_RECLAIM ";

    /// <summary>The line a worker writes to its standard output for the harness that owns it.</summary>
    public string Line() => Mark + JsonSerializer.Serialize(this, VerifyJson.Default.ReclaimCall);

    /// <summary>The call a worker's output line reports, or null for any other line.</summary>
    public static ReclaimCall? Parse(string line) =>
        line.StartsWith(Mark, StringComparison.Ordinal)
            ? JsonSerializer.Deserialize(line[Mark.Length..], VerifyJson.Default.ReclaimCall)
            : null;
}

/// <summary>How many orphaned events of one namespace the ledger holds at one instant, the instant as the database stores it.</summary>
public sealed record ReclaimInstant(long NamespaceId, string Instant, long Orphaned);

/// <summary>
/// What the mass-orphan case retains of a recovery: every reclaim call its workers reported, and the orphaned events of
/// each instant, which are diagnostic (certify.sql, check 19).
/// </summary>
public sealed record ReclaimEvidence(IReadOnlyList<ReclaimCall> Calls, IReadOnlyList<ReclaimInstant> Instants);

internal static class ReclaimCalls
{
    /// <summary>
    /// How long the last report may trail the ledger: a worker writes a call's report after the call commits, and the
    /// line reaches the harness through a pipe.
    /// </summary>
    private const int ReportLagSeconds = 10;

    /// <summary>
    /// The calls <paramref name="workers"/> reported, read once they settle as many attempts as the ledger records
    /// ended by recovery, or as they stand when the last report is overdue.
    /// </summary>
    public static async Task<ReclaimCall[]> ReportedAsync(IReadOnlyList<OwnedWorker> workers, long ended, CancellationToken ct)
    {
        ReclaimCall[] Read() => [.. workers.SelectMany(w => w.Reclaims)];
        try
        {
            await FaultCaseRunner.WaitAsync(() => Task.FromResult(Read().Sum(c => (long)c.Reclaimed) >= ended), ReportLagSeconds, ct);
        }
        catch (TimeoutException) { }
        return Read();
    }

    /// <summary>
    /// The bound a reclaim call is held to, read from what each call answered: no call settled more than a batch, every
    /// row a call answered is past the row it was given, and the calls together settled <paramref name="ended"/>
    /// attempts, as many as the ledger records ended by recovery.
    /// </summary>
    public static Check[] Check(IReadOnlyList<ReclaimCall> calls, long ended)
    {
        var settling = calls.Where(c => c.Reclaimed > 0).ToArray();
        var widest = settling.Select(c => c.Reclaimed).DefaultIfEmpty().Max();
        var answered = calls.Where(c => c.NextWorkerId is not null).ToArray();
        var stalled = answered.Count(c => (c.NextWorkerId!.Value, c.NextJobId!.Value).CompareTo((c.AfterWorkerId, c.AfterJobId)) <= 0);
        var settled = settling.Sum(c => (long)c.Reclaimed);
        return
        [
            new(
                "reclaim-call-size",
                "trial",
                widest <= ReclaimStuckJobsCommand.BatchSize,
                $"{settling.Length} reclaim calls settled attempts; the largest settled {widest}, and a call may settle {ReclaimStuckJobsCommand.BatchSize}."
            ),
            new(
                "reclaim-progress",
                "trial",
                stalled == 0,
                $"{answered.Length} reclaim calls answered a row to read on past; {stalled} answered one at or before the row they were given."
            ),
            new(
                "reclaim-accounting",
                "trial",
                settled == ended,
                $"The reported reclaim calls settled {settled} attempts; the ledger records {ended} ended by recovery."
            ),
        ];
    }
}

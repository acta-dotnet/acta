using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// The claim takes due rows in priority order however many rows around them it cannot take right now:
/// Suspended rows parked on an unbounded wait in the due rows' own band, and a higher band holding only
/// rows due later. Batches cross band boundaries in claim order, and the empty claim's horizon is the
/// earliest waiting instant across the bands.
/// </summary>
[ConformanceSpec(
    "claim-jobs.skew",
    "Claim returns only due rows, in claim order, past parked and delayed rows",
    Area = "Claim",
    Contract = "Parked waits and future rows in a higher band never enter a claim, due rows arrive in claim order across bands, and the horizon is the earliest waiting instant."
)]
public sealed class ClaimJobsSkewSpec : ClaimSkewTestBase
{
    private const int Batch = 4;

    [Fact(
        DisplayName = "Due rows claim in priority order past parked waits and a band of delayed High rows, then the horizon names the High band"
    )]
    public async Task Due_rows_claim_in_order_past_parked_and_delayed_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ns, workerId) = await ClaimantAsync(ct);
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var dbNow = await DbNowAsync(ct);

        // A parked wait carries no instant, so nothing but the claim's due test keeps it out of the due
        // Normal rows' band.
        await ParkManyAsync(ParkedRows, dbNow, ct);
        await EnqueueManyAsync(DelayedRows, JobPriorityCode.High, dbNow.AddHours(1), ct);

        // A Critical row whose bounded wait expired a minute ago: due before the Critical rows enqueued
        // due now, so it heads the claim.
        var expired = await EnqueueAsync(JobPriorityCode.Critical, dbNow.AddDays(1), ct);
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_suspended, next_run_at_utc = @p_deadline WHERE job_id = @p_job_id",
            ct,
            ("@p_suspended", (byte)JobStatusCode.Suspended),
            ("@p_deadline", dbNow.AddMinutes(-1)),
            ("@p_job_id", expired.JobId)
        );

        // Enqueued in claim order, each a millisecond after the one before: rows due at one instant claim in either order.
        JobPriorityCode[] due =
        [
            JobPriorityCode.Critical,
            JobPriorityCode.Critical,
            JobPriorityCode.Normal,
            JobPriorityCode.Normal,
            JobPriorityCode.Normal,
            JobPriorityCode.Bulk,
            JobPriorityCode.Bulk,
            JobPriorityCode.Bulk,
        ];
        var expected = new List<Guid> { expired.JobRef.Value };
        foreach (var (position, priority) in due.Index())
        {
            expected.Add((await EnqueueAsync(priority, dbNow.AddSeconds(-30).AddMilliseconds(position), ct)).JobRef.Value);
        }

        var store = Services.GetRequiredService<ExecutionOperations>();
        var batches = new List<Guid[]>();
        ClaimJobsResponse claimed;
        while ((claimed = await store.ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: Batch), leaseTtl, ct)).Jobs.Count > 0)
        {
            batches.Add([.. claimed.Jobs.Select(j => j.JobRef.Value).Order()]);
        }

        Assert.Equal(expected.Chunk(Batch).Select(c => c.Order().ToArray()), batches);

        var horizon = Assert.NotNull(claimed.Horizon);
        var high = await Db.From<JobStateEntity>().Where(r => r.NamespaceId == ns && r.Priority == JobPriorityCode.High).ToListAsync(ct);
        Assert.Equal(high.Min(r => r.NextRunAtUtc), horizon.NextReadyAtUtc);
    }
}

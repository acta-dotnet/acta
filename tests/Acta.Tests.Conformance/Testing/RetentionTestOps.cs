using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Test-support entry point into the Retention feature: one bounded purge sweep through a
/// <see cref="RetentionJob"/> built the way the job's generated invoker builds it.
/// </summary>
internal static class RetentionTestOps
{
    public static async Task<RetentionSweepCounts> PurgeAsync(
        IServiceProvider services,
        int namespaceId,
        int retentionDays,
        int batchSize,
        int maxIterations,
        CancellationToken ct,
        RetentionCursor? jobsCursor = null,
        bool sweepSystemEvents = false
    )
    {
        // The sweep's one warning names the namespace, as the job's own context would.
        var jobNamespace = (
            await services.GetRequiredService<IDbSession>().From<NamespaceEntity>().Where(n => n.Id == namespaceId).SingleOrDefaultAsync(ct)
        )!.NamespaceName;
        return await ActivatorUtilities
            .CreateInstance<RetentionJob>(services)
            .SweepAsync(
                new RetentionSweep(
                    namespaceId,
                    jobNamespace,
                    TimeSpan.FromDays(retentionDays),
                    batchSize,
                    maxIterations,
                    TimeSpan.FromSeconds(30),
                    jobsCursor,
                    SweepSystemEvents: sweepSystemEvents
                ),
                ct
            );
    }

    /// <summary>
    /// Repeat the bounded purge sweep until <paramref name="settled"/> reports the target rows gone (or
    /// <see cref="SpecWaits.Converge"/> passes, which then surfaces the genuine survivor to the caller's assert),
    /// and return the counts summed over every sweep it ran.
    /// </summary>
    /// <remarks>
    /// The test-side model of the production <c>sys.retention</c> job, which runs its deletes on a timer, repeatedly.
    /// A single sweep can miss an otherwise-eligible row for two reasons, neither of which the deletes promise not to
    /// have:
    /// <list type="bullet">
    /// <item>
    /// They stage a batch <c>WITH (UPDLOCK, READPAST)</c> / <c>FOR UPDATE SKIP LOCKED</c>, so a row
    /// another transaction holds is skipped this pass and caught the next. Conformance specs run in
    /// parallel against the shared <c>acta_test</c> tables, so a spec's own row can sit under an
    /// unrelated transaction's lock at the instant a one-shot purge runs.
    /// </item>
    /// <item>
    /// A row aged to "expired now" is expired to the microsecond. <c>jobs_state.retention_until_utc</c> is
    /// <c>datetime2(3)</c> and completion stamps it from <c>SYSUTCDATETIME()</c>, whose extra digits round
    /// - up, most of the time - into the stored millisecond. A zero-retention job is therefore stamped up
    /// to half a millisecond past its own completion, and a sweep that lands inside that window reads
    /// <c>retention_until_utc &gt;= @now</c> and takes nothing.
    /// </item>
    /// </list>
    /// Both settle on the next pass, which is what production does, so specs assert the settled retention
    /// outcome and the counts across the whole drain rather than what one pass happened to catch.
    /// Same shape as <see cref="RecoverySweep.ReclaimAtLeastOneAsync"/>, for the same reason.
    /// </remarks>
    public static async Task<RetentionSweepCounts> PurgeUntilAsync(
        IServiceProvider services,
        int namespaceId,
        int retentionDays,
        int batchSize,
        int maxIterations,
        Func<Task<bool>> settled,
        CancellationToken ct,
        bool sweepSystemEvents = false
    )
    {
        var elapsed = Stopwatch.StartNew();
        var total = default(RetentionSweepCounts);
        while (true)
        {
            var result = await PurgeAsync(
                services,
                namespaceId,
                retentionDays,
                batchSize,
                maxIterations,
                ct,
                total.JobsCursor,
                sweepSystemEvents
            );
            total = new RetentionSweepCounts(
                total.Jobs + result.Jobs,
                total.Events + result.Events,
                total.Alerts + result.Alerts,
                total.UndeliveredAlertsPurged + result.UndeliveredAlertsPurged,
                total.Workers + result.Workers,
                total.Locks + result.Locks,
                total.Lanes + result.Lanes,
                total.Schedules + result.Schedules,
                result.JobsCursor
            );
            if (await settled() || elapsed.Elapsed >= SpecWaits.Converge)
            {
                return total;
            }

            await Task.Delay(25, ct);
        }
    }

    /// <summary>
    /// Deletes one finished job as <c>sys.retention</c> does, leaving its events: its creation and its retention go a day
    /// into the past, and the sweep repeats until the row is gone. The job has no child, as retention deletes a tree
    /// from its leaves.
    /// </summary>
    public static async Task ExpireJobAsync(IServiceProvider services, int namespaceId, long jobId, CancellationToken ct)
    {
        await AgeJobAsync(services, jobId, ct);
        await SweepUntilGoneAsync(services, namespaceId, jobId, ct);
    }

    /// <summary>Moves one finished job's creation and retention a day into the past, so the next sweep deletes it.</summary>
    public static async Task AgeJobAsync(IServiceProvider services, long jobId, CancellationToken ct)
    {
        var db = services.GetRequiredService<IDbSession>();
        var aged = DateTime.UtcNow.AddDays(-1);
        await db.ExecuteRawAsync(
            "UPDATE {schema}.jobs SET created_at_utc = @p_created WHERE job_id = @p_id",
            ct,
            ("@p_created", aged),
            ("@p_id", jobId)
        );
        await db.From<JobStateEntity>()
            .Where(r => r.Id == jobId)
            .UpdateOnlyAsync(() => new JobStateEntity { RetentionUntilUtc = aged }, ct);
    }

    /// <summary>Sweeps the namespace as <c>sys.retention</c> does until the aged job is gone.</summary>
    public static async Task SweepUntilGoneAsync(IServiceProvider services, int namespaceId, long jobId, CancellationToken ct)
    {
        var db = services.GetRequiredService<IDbSession>();
        await PurgeUntilAsync(
            services,
            namespaceId,
            retentionDays: 30,
            batchSize: 1000,
            maxIterations: 50,
            async () => await db.From<JobEntity>().Where(j => j.Id == jobId).SingleOrDefaultAsync(ct) is null,
            ct
        );
        Assert.Null(await db.From<JobEntity>().Where(j => j.Id == jobId).SingleOrDefaultAsync(ct));
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Test-support enqueue over the enqueue handlers' inserts with the production row pipeline: each row prepared as the
/// request it spells, same-batch idempotency-key uniqueness, C#-side ref allocation, and ordinal reassembly - so specs
/// that build raw rows exercise the same path the handlers run.
/// </summary>
internal static class EnqueueTestOps
{
    public static async Task<EnqueueJobsResponse> EnqueueJobsAsync(
        IServiceProvider services,
        IReadOnlyList<JobEnqueueValues> rows,
        CancellationToken ct
    )
    {
        var canonical = Prepare(services, rows);
        EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(canonical);

        var refs = new Guid[canonical.Length];
        for (var i = 0; i < refs.Length; i++)
        {
            refs[i] = JobRef.New().Value;
        }

        if (canonical.Length == 1)
        {
            var one = await services.GetRequiredService<EnqueueJobHandler>().InsertAsync(canonical[0], refs[0], null, null, ct);
            return new EnqueueJobsResponse([new EnqueueJobResponse(one[0].JobId, one[0].JobRef, one[0].Action)]);
        }

        var outcomes = new EnqueueJobResponse[canonical.Length];
        foreach (var row in await services.GetRequiredService<EnqueueJobsHandler>().InsertAsync(canonical, refs, null, null, ct))
        {
            outcomes[row.Ordinal] = new EnqueueJobResponse(row.JobId, row.JobRef, row.Action);
        }

        return new EnqueueJobsResponse(outcomes);
    }

    public static async Task<EnqueueJobResponse> EnqueueJobAsync(IServiceProvider services, JobEnqueueValues row, CancellationToken ct) =>
        (await EnqueueJobsAsync(services, [row], ct)).Jobs[0];

    /// <summary>
    /// Each row as <see cref="JobEnqueue.Prepare"/> makes it from the request with the same members, so a spec's row is
    /// normalized and validated exactly as a caller's request is.
    /// </summary>
    public static JobEnqueueValues[] Prepare(IServiceProvider services, IReadOnlyList<JobEnqueueValues> rows)
    {
        var maxInlinePayloadBytes = services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;
        var prepared = new JobEnqueueValues[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var request = new EnqueueJobRequest(
                row.NamespaceName,
                row.JobName,
                row.Input,
                row.IdempotencyKey,
                row.CorrelationKey,
                row.ConcurrencyKey,
                row.PriorityOverride,
                row.NextRunAtUtc,
                row.DelaySeconds,
                row.Tags,
                row.ParentJobId,
                row.TenantName,
                row.OverrideParentTenant,
                row.Lane
            );
            (_, prepared[i]) = JobEnqueue.Prepare(request, $"{nameof(rows)}[{i}]", maxInlinePayloadBytes);
        }

        return prepared;
    }
}

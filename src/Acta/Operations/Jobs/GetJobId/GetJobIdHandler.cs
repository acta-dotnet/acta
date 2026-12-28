namespace Acta;

/// <summary>
/// <see cref="IJobs.GetIdAsync"/>: an id passes through without a round trip, and a ref, an idempotency key
/// (canonicalized first) or a permanent job's path resolves; no SQL of its own. Null when no job matches. A lookup that carries a ref addressed to
/// another ledger, one by id included, is refused before anything resolves.
/// </summary>
internal sealed class GetJobIdHandler(
    GetLedgerHandler getLedger,
    GetJobIdByRefHandler byRef,
    GetJobIdByIdempotencyKeyHandler byIdempotencyKey,
    GetJobIdBySlotHandler bySlot
)
{
    public async Task<GetJobIdResponse?> HandleAsync(GetJobIdQuery query, CancellationToken ct)
    {
        await getLedger.CheckAsync(query.Job.JobRef, ct);
        return await ResolveAsync(query.Job, ct) is { } jobId ? new GetJobIdResponse(jobId) : null;
    }

    private async ValueTask<long?> ResolveAsync(JobLookup job, CancellationToken ct) =>
        job.Kind switch
        {
            JobLookupKind.JobId => job.JobId,
            JobLookupKind.JobRef => (await byRef.HandleAsync(new GetJobIdByRefQuery(job.JobRef), ct))?.JobId,
            JobLookupKind.IdempotencyKey => (
                await byIdempotencyKey.HandleAsync(
                    new GetJobIdByIdempotencyKeyQuery(
                        NameSyntax.Canonicalize(job.JobNamespace!, nameof(job.JobNamespace)),
                        KeySyntax.Canonicalize(job.IdempotencyKey!, nameof(job.IdempotencyKey))
                    ),
                    ct
                )
            )?.JobId,
            JobLookupKind.Permanent => (await bySlot.HandleAsync(new GetJobIdBySlotQuery(job.JobNamespace!, job.JobName!), ct))?.JobId,
            _ => throw new ArgumentOutOfRangeException(nameof(job), job.Kind, "Unsupported job lookup kind."),
        };
}

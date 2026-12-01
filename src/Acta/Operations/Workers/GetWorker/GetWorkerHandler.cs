namespace Acta;

/// <summary><see cref="IWorkers.GetAsync"/>: one point read by ref, after the ref's ledger check.</summary>
internal sealed class GetWorkerHandler(GetLedgerHandler getLedger, IDbSession session)
{
    public async Task<GetWorkerResponse?> HandleAsync(GetWorkerQuery query, CancellationToken ct)
    {
        await getLedger.CheckAsync(query.WorkerRef, ct);
        return await session.QuerySingleAsync(
            "GetWorker",
            cmd => cmd.Add(session.Dialect, ActaSchema.Worker.WorkerRef, query.WorkerRef.Value),
            DbProjectionResolver.Resolve<GetWorkerResponse>(session.LedgerName),
            ct
        );
    }
}

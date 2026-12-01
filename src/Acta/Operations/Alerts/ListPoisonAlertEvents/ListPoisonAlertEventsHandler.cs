namespace Acta;

/// <summary>
/// <see cref="AlertsOperations.ListPoisonAlertEventsAsync"/>: each skipped event still in the event history, sought through its
/// job's timeline, with whether a later attempt's success of that job supersedes it.
/// </summary>
internal sealed class ListPoisonAlertEventsHandler(IDbSession session)
{
    public async Task<ListPoisonAlertEventsResponse> HandleAsync(ListPoisonAlertEventsQuery query, CancellationToken ct) =>
        new(
            await session.QueryListAsync(
                "ListPoisonAlertEvents",
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Event.NamespaceId, query.NamespaceId);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AlertPoisonEvents, query.PoisonJson);
                },
                DbProjectionResolver.Resolve<AlertableEvent>(),
                ct
            )
        );
}

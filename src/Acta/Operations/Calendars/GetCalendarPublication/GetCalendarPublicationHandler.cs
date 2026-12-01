namespace Acta;

/// <summary>Reads the family's current version and the asked-for one; an unknown namespace or family answers neither.</summary>
internal sealed class GetCalendarPublicationHandler(IDbSession session)
{
    public async Task<GetCalendarPublicationResponse> HandleAsync(GetCalendarPublicationQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "GetCalendarPublication",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, query.JobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Calendar.CalendarName, query.CalendarName);
                cmd.Add(session.Dialect, ActaSchema.Calendar.Version, DbParams.Int32Version(query.Version));
            },
            DbProjectionResolver.Resolve<FamilyVersion>(),
            ct
        );
        return new(
            rows.FirstOrDefault(row => row.Status == CalendarStatusCode.Published),
            rows.FirstOrDefault(row => row.Version == query.Version)
        );
    }
}

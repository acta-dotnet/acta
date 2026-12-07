using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// GET /calendars/{jobNamespace}/{calendarName}/detail: the calendar screen in one request, composed by
/// <see cref="GetCalendarDetailResponse"/>.
/// </summary>
internal static class GetCalendarDetailEndpoint
{
    public static void Map(RouteGroupBuilder reads, Func<HttpContext, CalendarLookup> key) =>
        reads
            .MapDetail(
                "/calendars/{jobNamespace}/{calendarName}/detail",
                new("getCalendarDetail", ActaPermissions.Read),
                "Read a calendar family with the first page of its versions and of the schedules that name it",
                "Calendar",
                ActaApiResponseJsonContext.Relaxed.GetCalendarDetailResponse,
                (http, call) =>
                    GetCalendarDetailResponse.ComposeAsync(
                        call.Jobs.Calendars,
                        key(http),
                        QueryReader.Bind(http.Request, static query => query.Long("version")),
                        call.Ct
                    )
            )
            .WithQueryParameters([.. QueryParameterDocExtensions.CalendarVersion]);
}

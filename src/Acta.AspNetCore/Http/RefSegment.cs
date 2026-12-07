using Microsoft.AspNetCore.Http;

namespace Acta.AspNetCore;

/// <summary>
/// The one answer every ref-addressed route gives a route segment that does not parse: 400 Bad Request, leaving
/// 404 exclusively for a well-formed ref that names no row.
/// </summary>
internal static class RefSegment
{
    public static IResult Malformed(string parameterName, string entity) =>
        Results.Problem(
            statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid request.",
            detail: $"{parameterName} is not a valid {entity} ref."
        );
}

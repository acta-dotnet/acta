using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acta.AspNetCore;

/// <summary>
/// The filters the API's routes run behind: the error backstop and no-store on every route, outermost first, and the body
/// ceiling on a route that reads a body.
/// </summary>
internal static class ApiFilters
{
    /// <summary>
    /// Never surface a raw 500 or stack from the API: an unhandled exception becomes a problem document the dashboard
    /// shows as a banner and retries. Known input errors are mapped to 400 and 404 by the routes before they get here.
    /// </summary>
    public static async ValueTask<object?> ErrorBackstop(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (OperationCanceledException) when (context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected or the host is shutting down mid-request: not a fault, no log,
            // and do not rethrow into developer exception middleware. A connected test transport
            // can observe 499; a genuinely disconnected client has no response channel left.
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (EnqueueRejectedException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Enqueue rejected.",
                detail: ex.Message,
                extensions: new Dictionary<string, object?>
                {
                    ["reasonCode"] = JsonNamingPolicy.KebabCaseLower.ConvertName(ex.Reason.ToString()),
                }
            );
        }
        catch (LedgerMismatchException ex)
        {
            // Any route may take a ref, so the refusal is mapped here: the 400 of malformed input, with its reasonCode.
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request.",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["reasonCode"] = RouteTable.LedgerMismatchReasonCode }
            );
        }
        catch (PayloadTooLargeException ex)
        {
            // The BoundedReadStream ceiling tripped mid-read (a chunked body that outran its
            // declared length). Same type the ledger throws for an oversized payload.
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Request body too large.", detail: ex.Message);
        }
        catch (BadHttpRequestException ex)
        {
            // The server itself rejected the request (malformed framing, bad chunked encoding).
            return Results.Problem(statusCode: ex.StatusCode, title: "Invalid request.", detail: ex.Message);
        }
        catch (Exception ex)
        {
            if (context.HttpContext.RequestServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory loggerFactory)
            {
                ActaAspNetCoreLog.UnhandledApiException(loggerFactory.CreateLogger("Acta.AspNetCore"), ex);
            }

            // Classify without echoing exception text: driver messages can carry connection
            // strings. A fixed reason keyed off the exception family stays safe and still tells
            // a local developer what actually broke; the full detail is in the host log above.
            // Only the known-transient family (database/network/timeout, including a provider
            // command timeout surfacing as a non-abort cancellation) reports 503 retry-later;
            // anything else is a server fault and reports 500 so it is never mistaken for a
            // recoverable outage.
            var transientFailure = false;
            for (var cause = ex; cause is not null; cause = cause.InnerException)
            {
                // SQLSTATE class 22 is a data exception: a value of the request the database will not store, as PostgreSQL
                // will not store a NUL in text. A retry meets the same answer, so it is the caller's 400, not an outage.
                if (cause is System.Data.Common.DbException { SqlState: ['2', '2', ..] })
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status400BadRequest,
                        title: "Invalid request.",
                        detail: "The database refused a value in the request."
                    );
                }

                if (
                    cause
                    is System.Data.Common.DbException
                        or System.Net.Sockets.SocketException
                        or TimeoutException
                        or OperationCanceledException
                )
                {
                    transientFailure = true;
                    break;
                }
            }

            return transientFailure
                ? Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Service unavailable.",
                    detail: "The Acta API is temporarily unavailable: the database is unreachable or rejected the request."
                )
                : Results.Problem(
                    statusCode: StatusCodes.Status500InternalServerError,
                    title: "Internal server error.",
                    detail: "The Acta API failed to process the request; see the host log for detail."
                );
        }
    }

    private static readonly ConditionalWeakTable<Endpoint, FrozenSet<string>> DeclaredQueryCache = new();

    /// <summary>
    /// Refuses a query parameter the route does not declare, naming it and the ones the route takes: a mistyped filter
    /// must not answer as if no filter had been sent. A name matches in any case, as a query string is read.
    /// </summary>
    public static async ValueTask<object?> DeclaredQuery(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.Query.Count > 0)
        {
            var declared = http.GetEndpoint() is { } endpoint
                ? DeclaredQueryCache.GetValue(endpoint, static ep =>
                    ep.Metadata.GetOrderedMetadata<QueryParameterDoc>()
                        .Select(static doc => doc.Name)
                        .ToFrozenSet(StringComparer.OrdinalIgnoreCase)
                )
                : FrozenSet<string>.Empty;
            foreach (var name in http.Request.Query.Keys)
            {
                if (!declared.Contains(name))
                {
                    return RouteTable.BadRequest(
                        declared.Count == 0
                            ? $"Unknown query parameter '{name}'. This route takes no query parameter."
                            : $"Unknown query parameter '{name}'. This route takes: {string.Join(", ", declared.Order(StringComparer.Ordinal))}."
                    );
                }
            }
        }

        return await next(context);
    }

    public static async ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    }

    /// <summary>
    /// The aggregate request-body ceiling. A declared length past it is refused up front; the bounded stream keeps it
    /// enforced for chunked bodies, surfacing an overrun as the 413 the error backstop translates.
    /// </summary>
    public static async ValueTask<object?> BodyCeiling(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;

        // The one payload cap, read from the runtime options. A body the ledger would
        // refuse is refused here, with the same number rather than a second one.
        var cap = context.HttpContext.RequestServices.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;

        if (request.ContentLength is { } declared && declared > cap)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Request body too large.",
                detail: $"Request bodies on this endpoint are capped at {cap} bytes."
            );
        }

        request.Body = new BoundedReadStream(request.Body, cap);
        return await next(context);
    }
}

/// <summary>
/// Read-only pass-through over a request body that throws <see cref="PayloadTooLargeException"/> once
/// more than <paramref name="maxBytes"/> bytes arrive. The declared Content-Length is checked before
/// reading starts; this counting guard is what makes the ceiling hold for chunked bodies too.
/// <para>
/// One concept, one exception: an oversized body raises the same type the ledger raises for an
/// oversized payload, and the API error filter maps it to 413 wherever it comes from.
/// </para>
/// </summary>
internal sealed class BoundedReadStream(Stream inner, int maxBytes) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int read)
    {
        _read += read;
        return _read > maxBytes ? throw new PayloadTooLargeException("request body", (int)Math.Min(_read, int.MaxValue), maxBytes) : read;
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

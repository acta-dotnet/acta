using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;

namespace Acta.AspNetCore;

/// <summary>
/// Shared request validation for the control endpoints: the confirmation every control passes, a
/// JSON-only body, and reason-message normalization (trim, empty becomes null, length cap). The
/// route's job ref is parsed before this runs.
/// </summary>
internal static class ControlEndpointValidation
{
    /// <summary>A body's instant as the API reads it: a value with no offset is UTC, as its member's name says.</summary>
    internal static DateTimeOffset Instant(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value);

    // The path names the member at fault, an unknown one included, so a caller can fix its body.
    private static IResult InvalidBody(JsonException ex, JsonTypeInfo body) =>
        Problem(
            StatusCodes.Status400BadRequest,
            "Invalid request body.",
            MissingMembers(ex, body) is [_, ..] missing
                    ? $"The control request body leaves out {string.Join(", ", missing)}, which this endpoint requires."
                : ex.Path is { Length: > 1 } path
                    ? $"The control request body is not valid at '{path}': malformed JSON, a wrong type, or a member this endpoint does not take."
                : "The control request body is not valid JSON."
        );

    // A member its record requires and the body leaves out fails the read at the object that lacks it, and the serializer's
    // message quotes the member's name. The path, such as $.overrides or $.tags[0], is walked through the body's metadata
    // to that object, so only a member it requires is named; a reader or converter failure carries an inner exception, and
    // a path in brackets and quotes names no member of a record, so neither names one.
    private static string[] MissingMembers(JsonException ex, JsonTypeInfo body)
    {
        if (ex.InnerException is not null || ex.Path is not ['$', ..] path || path.Contains('\'', StringComparison.Ordinal))
        {
            return [];
        }

        JsonTypeInfo? at = body;
        foreach (var step in path.Split('.')[1..])
        {
            // A member's name, then an [index] for each list it steps into.
            var parts = step.Split('[');
            at = Resolve(at, at?.Properties.FirstOrDefault(p => p.Name == parts[0])?.PropertyType);
            foreach (var _ in parts[1..])
            {
                at = Resolve(at, at?.ElementType);
            }
        }

        return at is null
            ? []
            :
            [
                .. at
                    .Properties.Where(p => p.IsRequired && ex.Message.Contains($"'{p.Name}'", StringComparison.Ordinal))
                    .Select(p => $"'{path}.{p.Name}'"),
            ];

        static JsonTypeInfo? Resolve(JsonTypeInfo? from, Type? type) =>
            from is not null && type is not null && from.Options.TryGetTypeInfo(type, out var info) ? info : null;
    }

    /// <summary>
    /// The reason-message length cap shared by every control endpoint. Returns a 400 problem result
    /// when the (already-trimmed) reason exceeds <see cref="ActaEndpointOptions.MaxReasonMessageLength"/>,
    /// else null.
    /// </summary>
    internal static IResult? ValidateReasonLength(string reason, ActaEndpointOptions options) =>
        reason.Length > options.MaxReasonMessageLength
            ? Problem(
                StatusCodes.Status400BadRequest,
                "Reason message too long.",
                $"Reason messages are capped at {options.MaxReasonMessageLength} characters."
            )
            : null;

    /// <summary>Throws the field's 400 when an optional field exceeds its product limit; for a route table's verbs.</summary>
    internal static void RequireLength(string? value, string fieldName, int maxLength)
    {
        if (value is { Length: var length } && length > maxLength)
        {
            throw new InvalidControlException("Invalid field.", $"{fieldName} must not exceed {maxLength} characters ({length} given).");
        }
    }

    /// <summary>Returns a field-specific 400 response when an optional field exceeds its product limit.</summary>
    internal static IResult? ValidateLength(string? value, string fieldName, int maxLength) =>
        value is { Length: var length } && length > maxLength
            ? Problem(
                StatusCodes.Status400BadRequest,
                "Invalid field.",
                $"{fieldName} must not exceed {maxLength} characters ({length} given)."
            )
            : null;

    /// <summary>
    /// Reads a JSON request body: 415 when it is not application/json, and 400 when it is malformed JSON. A
    /// <paramref name="required"/> body that is JSON null is the 400 too; an optional one may be left out altogether,
    /// which reads as (null, null), so a verb whose body carries only optional extras (a reason, a scope) acts with
    /// defaults. Field validation stays with the caller.
    /// </summary>
    public static async Task<(T? Body, IResult? Error)> ReadJsonBodyAsync<T>(
        HttpContext http,
        JsonTypeInfo<T> typeInfo,
        bool required,
        CancellationToken ct
    )
        where T : class
    {
        if (!required && !await HasBodyAsync(http.Request, ct))
        {
            return (null, null);
        }

        if (!http.Request.HasJsonContentType())
        {
            return (
                null,
                Problem(
                    StatusCodes.Status415UnsupportedMediaType,
                    "Unsupported content type.",
                    required ? "Control requests must send application/json." : "Control requests with a body must send application/json."
                )
            );
        }

        T? body;
        try
        {
            body = await http.Request.ReadFromJsonAsync(typeInfo, ct);
        }
        catch (JsonException ex)
        {
            return (null, InvalidBody(ex, typeInfo));
        }
        catch (InvalidOperationException)
        {
            // The content type names a charset this server has no encoding for; the JSON media type alone passed above.
            return (
                null,
                Problem(
                    StatusCodes.Status415UnsupportedMediaType,
                    "Unsupported content type.",
                    "The request body's charset is not one this server reads; send UTF-8."
                )
            );
        }

        return body is null && required
            ? (null, Problem(StatusCodes.Status400BadRequest, "Missing request body.", "A control request requires a JSON body."))
            : (body, null);
    }

    /// <summary>
    /// Reads an optional JSON request body to raw bytes for pass-through payloads. Returns null bytes
    /// when no body is present (a presence-only request); a 415 problem when a body is present but not
    /// application/json. The caller wraps the bytes in whatever payload shape it needs. The route's body
    /// ceiling bounds the read; <paramref name="maxBytes"/> is its cap, which sizes each read.
    /// </summary>
    public static async Task<(byte[]? Bytes, IResult? Error)> ReadOptionalJsonBytesAsync(
        HttpContext http,
        int maxBytes,
        CancellationToken ct
    )
    {
        if (!await HasBodyAsync(http.Request, ct))
        {
            return (null, null);
        }

        if (!http.Request.HasJsonContentType())
        {
            return (
                null,
                Problem(
                    StatusCodes.Status415UnsupportedMediaType,
                    "Unsupported content type.",
                    "Request bodies must be sent as application/json."
                )
            );
        }

        using var buffer = new MemoryStream();
        var readBufferSize = maxBytes >= 16 * 1024 ? 16 * 1024 : maxBytes + 1;
        var readBuffer = ArrayPool<byte>.Shared.Rent(readBufferSize);
        try
        {
            while (true)
            {
                var read = await http.Request.Body.ReadAsync(readBuffer.AsMemory(0, readBufferSize), ct);
                if (read == 0)
                {
                    break;
                }

                await buffer.WriteAsync(readBuffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }

        var bytes = buffer.ToArray();
        return (bytes.Length == 0 ? null : bytes, null);
    }

    /// <summary>
    /// Whether the request carries a body, for the optional-body readers: its bytes decide, never its headers alone. A
    /// declared length answers it; without one the stream itself is asked. So a client that declares application/json
    /// on a call it sends no body with, as generated clients do, acts with the defaults like any bodyless call, and a
    /// body sent with no length and no content type (a chunked or HTTP/2 stream) is still seen and answers its 415
    /// instead of being read as absent, which would turn a scoped outbox discard into one over every quarantined row.
    /// </summary>
    private static async ValueTask<bool> HasBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is { } length)
        {
            return length > 0;
        }

        // This awaits a network read, so a caller that opens a chunked body and then sends nothing holds
        // the endpoint until Kestrel's minimum-data-rate limit aborts it or the client disconnects. That
        // is the same exposure every body-reading endpoint on this API already carries, bounded by the
        // same server limit, and it is accepted rather than overlooked. Buffering first keeps the peeked
        // byte for the reader that follows.
        request.EnableBuffering();
        var probe = new byte[1];
        var read = await request.Body.ReadAsync(probe, ct);
        request.Body.Position = 0;
        return read > 0;
    }

    /// <summary>
    /// The confirmation every control passes before its route reads anything: a 400 unless the request carries the
    /// confirmation header with the value <c>true</c>, a JSON content type, or a <c>Bearer</c> authorization header. A
    /// page on another origin can send none of the three without a CORS preflight, so a cross-site form post never
    /// passes. Only <c>Bearer</c> counts among authorization schemes, because a browser attaches the others by itself.
    /// </summary>
    internal static IResult? CheckConfirmation(HttpContext http, ActaEndpointOptions options)
    {
        var request = http.Request;
        return
            !options.Advanced.RequireControlConfirmation
            || request.Headers[options.Advanced.ControlConfirmationHeaderName] is [var confirmation, ..]
                && string.Equals(confirmation, "true", StringComparison.Ordinal)
            || request.HasJsonContentType()
            || request.Headers.Authorization.Any(value => value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
            ? null
            : Problem(
                StatusCodes.Status400BadRequest,
                "Control request not confirmed.",
                $"A control needs {options.Advanced.ControlConfirmationHeaderName}: true, a JSON content type, or a Bearer authorization header."
            );
    }

    internal static IResult Problem(int statusCode, string title, string detail) =>
        Results.Problem(statusCode: statusCode, title: title, detail: detail);
}

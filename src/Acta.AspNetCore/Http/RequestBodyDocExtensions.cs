using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Acta.AspNetCore;

internal static class RequestBodyDocExtensions
{
    /// <summary>
    /// Declares the <c>application/json</c> body <typeparamref name="TBody"/> this endpoint reads, and caps it: a body past
    /// the ceiling is the 413, one in another content type the 415, and malformed JSON the 400. <paramref name="optional"/>
    /// marks a body the endpoint acts without.
    /// </summary>
    public static RouteHandlerBuilder AcceptsJson<TBody>(this RouteHandlerBuilder builder, bool optional = false)
        where TBody : notnull =>
        builder
            .WithMetadata(new RequestBodyDoc(typeof(TBody), optional))
            .AddEndpointFilter(ApiFilters.BodyCeiling)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
}

/// <summary>
/// Endpoint metadata naming the JSON body read through <see cref="ControlEndpointValidation"/> so test-only OpenAPI
/// generation sees the payload without registering <c>IAcceptsMetadata</c>, which would reject missing or wrong-typed
/// bodies in routing before the handler can return Acta's problem document or apply optional-body defaults.
/// </summary>
internal sealed class RequestBodyDoc
{
    public readonly Type BodyType;
    public readonly bool Optional;

    public RequestBodyDoc(Type BodyType, bool Optional)
    {
        this.BodyType = BodyType;
        this.Optional = Optional;
    }
}

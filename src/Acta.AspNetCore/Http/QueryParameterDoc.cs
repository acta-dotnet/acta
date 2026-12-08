namespace Acta.AspNetCore;

/// <summary>
/// Endpoint metadata describing one query-string parameter an endpoint reads through
/// <see cref="QueryReader"/>. Binding by <c>HttpContext.Request.Query</c> keeps the handlers
/// allocation-lean but leaves the generated OpenAPI document blind to the filter surface, so each
/// endpoint declares its parameters with this record and the (test-only) document generation
/// renders them; the product assembly stays free of any OpenAPI dependency.
/// <see cref="CodeKind"/> names a persisted code family (its <c>CodeKind</c> slug) whose kebab
/// codes are the parameter's accepted values; the generator resolves them from
/// <c>CodeManifests</c> so the documented vocabulary can never drift from the model.
/// <c>QueryDocCoverageTests</c> holds each endpoint's declarations equal to the query keys its
/// handler actually reads. <see cref="Minimum"/> and <see cref="Default"/> are an integer's least
/// value a caller sends and the value the endpoint takes when it is omitted.
/// </summary>
internal sealed class QueryParameterDoc
{
    public readonly string Name;
    public readonly QueryParameterKind Kind;
    public readonly string Description;
    public readonly bool Repeatable;
    public readonly bool Required;
    public readonly string? CodeKind;
    public readonly int? Minimum;
    public readonly int? Default;

    public QueryParameterDoc(
        string Name,
        QueryParameterKind Kind,
        string Description,
        bool Repeatable = false,
        bool Required = false,
        string? CodeKind = null,
        int? Minimum = null,
        int? Default = null
    )
    {
        this.Name = Name;
        this.Kind = Kind;
        this.Description = Description;
        this.Repeatable = Repeatable;
        this.Required = Required;
        this.CodeKind = CodeKind;
        this.Minimum = Minimum;
        this.Default = Default;
    }
}

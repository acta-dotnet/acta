namespace Acta.AspNetCore;

/// <summary>
/// Endpoint metadata naming a response header an operation sets on its successful answers, with
/// what it carries; the (test-only) OpenAPI generation renders it on each 2xx response (such as
/// <c>Location</c> on enqueue and dynamic schedule upsert).
/// </summary>
internal sealed class ResponseHeaderDoc
{
    public readonly string Name;
    public readonly string Description;

    public ResponseHeaderDoc(string Name, string Description)
    {
        this.Name = Name;
        this.Description = Description;
    }
}

namespace Acta;

/// <summary>The idempotency key to resolve within a namespace, both already canonical.</summary>
internal sealed class GetJobIdByIdempotencyKeyQuery
{
    public readonly string JobNamespace;
    public readonly string IdempotencyKey;

    public GetJobIdByIdempotencyKeyQuery(string JobNamespace, string IdempotencyKey)
    {
        this.JobNamespace = JobNamespace;
        this.IdempotencyKey = IdempotencyKey;
    }
}

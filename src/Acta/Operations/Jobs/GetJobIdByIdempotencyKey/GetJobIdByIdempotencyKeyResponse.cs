namespace Acta;

/// <summary>The id of the root job holding the idempotency key.</summary>
internal sealed class GetJobIdByIdempotencyKeyResponse
{
    public readonly long JobId;

    public GetJobIdByIdempotencyKeyResponse(long JobId)
    {
        this.JobId = JobId;
    }
}

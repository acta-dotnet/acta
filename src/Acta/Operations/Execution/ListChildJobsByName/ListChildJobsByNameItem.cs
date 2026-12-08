namespace Acta;

/// <summary>One child found by its name, the idempotency key its parent started it under.</summary>
[DbProjection(ByName = true)]
internal sealed class ListChildJobsByNameItem
{
    public readonly long JobId;
    public readonly JobRef JobRef;
    public readonly string IdempotencyKey;

    public ListChildJobsByNameItem(long JobId, JobRef JobRef, string IdempotencyKey)
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.IdempotencyKey = IdempotencyKey;
    }
}

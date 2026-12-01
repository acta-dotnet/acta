using Xunit;

namespace Acta.Tests.Jobs;

public sealed class BatchDeduplicationScopeTests
{
    [Fact]
    public void Root_duplicate_reports_namespace_and_ordinals()
    {
        JobEnqueueValues[] rows = [Prepared("billing", "invoice-7"), Prepared("Billing", "other"), Prepared("BILLING", " invoice-7 ")];

        var exception = Assert.Throws<DuplicateIdempotencyKeyInBatchException>(() =>
            EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows)
        );

        Assert.Equal("invoice-7", exception.IdempotencyKey);
        Assert.Equal("billing", exception.RootJobNamespace);
        Assert.Null(exception.ParentJobId);
        Assert.Equal(0, exception.FirstOrdinal);
        Assert.Equal(2, exception.SecondOrdinal);
    }

    [Fact]
    public void Root_keys_that_differ_only_by_case_are_two_keys()
    {
        JobEnqueueValues[] rows = [Prepared("billing", "invoice-7"), Prepared("billing", "Invoice-7")];

        EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows);
    }

    [Fact]
    public void Same_root_key_in_different_namespaces_is_allowed()
    {
        JobEnqueueValues[] rows = [Root("billing", "invoice-7"), Root("shipping", "invoice-7")];

        EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows);
    }

    [Fact]
    public void Child_duplicate_reports_parent_and_ordinals()
    {
        JobEnqueueValues[] rows = [Child(42, "line-7"), Child(42, "other"), Child(42, "line-7")];

        var exception = Assert.Throws<DuplicateIdempotencyKeyInBatchException>(() =>
            EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows)
        );

        Assert.Equal("line-7", exception.IdempotencyKey);
        Assert.Null(exception.RootJobNamespace);
        Assert.Equal(42, exception.ParentJobId);
        Assert.Equal(0, exception.FirstOrdinal);
        Assert.Equal(2, exception.SecondOrdinal);
    }

    [Fact]
    public void Same_child_key_under_different_parents_is_allowed()
    {
        JobEnqueueValues[] rows = [Child(42, "line-7"), Child(43, "line-7")];

        EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows);
    }

    [Fact]
    public void Root_and_child_boundaries_do_not_collide()
    {
        JobEnqueueValues[] rows = [Root("billing", "invoice-7"), Child(42, "invoice-7")];

        EnqueueJobsHandler.ValidateIdempotencyKeyUniqueness(rows);
    }

    /// <summary>The row a caller's root request becomes on the enqueue path, as the batch check receives it.</summary>
    private static JobEnqueueValues Prepared(string jobNamespace, string idempotencyKey) =>
        JobEnqueue.Prepare(new EnqueueJobRequest(jobNamespace, "job", IdempotencyKey: idempotencyKey), "request", int.MaxValue).Row;

    private static JobEnqueueValues Root(string jobNamespace, string idempotencyKey) =>
        new(jobNamespace, "job", JobPayload.None, IdempotencyKey: idempotencyKey);

    private static JobEnqueueValues Child(long parentJobId, string idempotencyKey) =>
        new("billing", "job", JobPayload.None, IdempotencyKey: idempotencyKey, ParentJobId: parentJobId);
}

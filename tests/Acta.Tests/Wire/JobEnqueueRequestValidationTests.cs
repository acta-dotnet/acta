using Xunit;

namespace Acta.Tests.Wire;

public sealed class JobEnqueueRequestValidationTests
{
    private const string Ns = "billing";
    private const string Name = "send-invoice";

    [Fact]
    public void NormalizeAndValidate_folds_names_and_keeps_keys_and_display_values_exact()
    {
        var request = new EnqueueJobRequest(
            "Billing",
            "Send-Invoice",
            IdempotencyKey: " Order-1 ",
            CorrelationKey: "Trace-A",
            ConcurrencyKey: "Mutex-A",
            Tags: [new TagInput("Env.Prod", "EU-West")],
            TenantName: "Tenant-A"
        )
        {
            Lane = "ORDER-1",
        };

        var normalized = JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request));

        Assert.Equal("billing", normalized.JobNamespace);
        Assert.Equal("send-invoice", normalized.JobName);
        Assert.Equal("Order-1", normalized.IdempotencyKey);
        Assert.Equal("Trace-A", normalized.CorrelationKey);
        Assert.Equal("Mutex-A", normalized.ConcurrencyKey);
        Assert.Equal("tenant-a", normalized.TenantName);
        Assert.Equal("order-1", normalized.Lane);
        var tag = Assert.Single(normalized.Tags!);
        Assert.Equal("env.prod", tag.Name);
        Assert.Equal("EU-West", tag.Value);
    }

    [Fact]
    public void NormalizeAndValidate_accepts_relaxed_tenant_lane_and_tag_names()
    {
        var request = new EnqueueJobRequest(
            Ns,
            Name,
            Tags: [new TagInput("Charge.1042", "ok"), new TagInput("Audit.Job_019a4f", "1")],
            TenantName: " Customer_42 "
        )
        {
            Lane = "1042",
        };

        var normalized = JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request));

        Assert.Equal("customer_42", normalized.TenantName);
        Assert.Equal("1042", normalized.Lane);
        Assert.Equal(["charge.1042", "audit.job_019a4f"], normalized.Tags!.Select(t => t.Name));
    }

    [Fact]
    public void Only_the_idempotency_key_reserves_the_sys_prefix()
    {
        var request = new EnqueueJobRequest(Ns, Name, ConcurrencyKey: "sys.mutex", CorrelationKey: "sys.trace");

        var normalized = JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request));

        Assert.Equal("sys.mutex", normalized.ConcurrencyKey);
        Assert.Equal("sys.trace", normalized.CorrelationKey);
    }

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public void NormalizeAndValidate_rejects_invalid_public_edge_inputs(EnqueueJobRequest request)
    {
        Assert.ThrowsAny<ArgumentException>(() => JobEnqueueRequestValidation.NormalizeAndValidate(request, nameof(request)));
    }

    public static TheoryData<EnqueueJobRequest> InvalidRequests() =>
        [
            new EnqueueJobRequest("bad namespace", Name),
            new EnqueueJobRequest("SYS", Name),
            new EnqueueJobRequest(Ns, "Sys.Send-Invoice"),
            new EnqueueJobRequest(Ns, new string('a', NameSyntax.ExtendedMaxLength + 1)),
            new EnqueueJobRequest(Ns, Name, IdempotencyKey: "sys.reserved"),
            new EnqueueJobRequest(Ns, Name, IdempotencyKey: "SYS.Reserved"),
            new EnqueueJobRequest(Ns, Name, IdempotencyKey: " sys.reserved"),
            new EnqueueJobRequest(Ns, Name, IdempotencyKey: "nul\0inside"),
            new EnqueueJobRequest(Ns, Name, CorrelationKey: "half-\ud83d"),
            new EnqueueJobRequest(Ns, Name, ConcurrencyKey: "\ude00-half"),
            new EnqueueJobRequest(Ns, Name, TenantName: "_tenant"),
            new EnqueueJobRequest(Ns, Name, TenantName: "tenant_"),
            new EnqueueJobRequest(Ns, Name) { Lane = "order:42" },
            new EnqueueJobRequest(Ns, Name) { Lane = "order_" },
            new EnqueueJobRequest(Ns, Name, ConcurrencyKey: new string('x', NameSyntax.ExtendedMaxLength + 1)),
            new EnqueueJobRequest(Ns, Name, TenantName: " "),
            new EnqueueJobRequest(Ns, Name, CorrelationKey: new string('c', NameSyntax.ExtendedMaxLength + 1)),
            new EnqueueJobRequest(Ns, Name, Tags: [new TagInput("bad tag", null)]),
            new EnqueueJobRequest(Ns, Name, Tags: [new TagInput("env_", null)]),
            new EnqueueJobRequest(Ns, Name, Tags: [new TagInput("Sys.Prod", "blue")]),
            new EnqueueJobRequest(Ns, Name, Tags: [new TagInput("ok", new string('v', NameSyntax.ExtendedMaxLength + 1))]),
            new EnqueueJobRequest(Ns, Name, Tags: [null!]),
            new EnqueueJobRequest(Ns, Name, NextRunAtUtc: DateTime.UtcNow, DelaySeconds: 1),
            new EnqueueJobRequest(Ns, Name, DelaySeconds: -1),
            new EnqueueJobRequest(Ns, Name, ParentJobId: 0),
            new EnqueueJobRequest(Ns, Name, ParentJobId: 5) { OverrideParentTenant = true },
            new EnqueueJobRequest(Ns, Name, TenantName: "acme") { OverrideParentTenant = true },
            new EnqueueJobRequest(Ns, Name, Priority: (JobPriority)255),
            new EnqueueJobRequest(Ns, Name, Priority: JobPriority.Unspecified),
        ];
}

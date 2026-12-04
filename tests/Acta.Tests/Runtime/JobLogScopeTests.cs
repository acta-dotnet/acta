using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The per-attempt logging-scope field contract: every log line emitted while a job runs carries the
/// job identity (id, name, namespace, execution number, worker id) and the correlation key when set.
/// These field names are the operator-facing log property names; renaming one breaks log queries.
/// </summary>
public sealed class JobLogScopeTests
{
    [Fact]
    public void Scope_carries_job_identity_fields()
    {
        var jobRef = JobRef.New().ToString();
        var fields = Fields(ActaLog.JobScopeState(42, jobRef, "send-receipt", "billing", 3, 7, actaCorrelationKey: null, actaLedger: null));

        Assert.Equal(42L, fields["ActaJobId"]);
        // The ref as the dashboard and the API show it, so a line found by it and a job opened by it are the same job.
        Assert.Equal(jobRef, fields["ActaJobRef"]);
        Assert.Equal("send-receipt", fields["ActaJobName"]);
        Assert.Equal("billing", fields["ActaNamespace"]);
        Assert.Equal(3L, fields["ActaExecutionNumber"]);
        Assert.Equal(7L, fields["ActaWorkerId"]);
    }

    [Fact]
    public void Scope_omits_correlation_key_when_absent()
    {
        var fields = Fields(ActaLog.JobScopeState(1, "ref", "j", "ns", 1, 1, actaCorrelationKey: null, actaLedger: null));

        Assert.DoesNotContain("ActaCorrelationKey", fields.Keys);
    }

    [Fact]
    public void Scope_includes_correlation_key_when_present()
    {
        var fields = Fields(ActaLog.JobScopeState(1, "ref", "j", "ns", 1, 1, actaCorrelationKey: "order-abc-123", actaLedger: null));

        Assert.Equal("order-abc-123", fields["ActaCorrelationKey"]);
    }

    [Fact]
    public void Scope_names_the_ledger_only_when_it_has_a_name()
    {
        var named = Fields(ActaLog.JobScopeState(1, "ref@eu", "j", "ns", 1, 1, actaCorrelationKey: null, actaLedger: "eu"));
        var unnamed = Fields(ActaLog.JobScopeState(1, "ref", "j", "ns", 1, 1, actaCorrelationKey: null, actaLedger: null));

        Assert.Equal("eu", named["ActaLedger"]);
        Assert.DoesNotContain("ActaLedger", unnamed.Keys);
    }

    private static IReadOnlyDictionary<string, object> Fields(IReadOnlyList<KeyValuePair<string, object>> scope) =>
        scope.ToDictionary(kv => kv.Key, kv => kv.Value);
}

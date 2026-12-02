using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// A job's namespace is a compile-time fact of its manifest, on the path a production container takes, which overrides
/// no namespace: a worker runs in the namespace its manifest declares, one per namespace, and a generated call or an
/// input enqueues with no registration call.
/// </summary>
public sealed class CompileTimeNamespaceTests
{
    private sealed record UnknownInput(int N);

    [Fact]
    public void AddWorker_runs_the_worker_in_the_namespace_its_manifest_declares()
    {
        var builder = new ActaBuilder(new ServiceCollection());

        builder.AddWorker<PaymentsManifest>(w => w.OwnerTeam = "billing");

        var worker = Assert.Single(builder.Workers);
        Assert.Equal(("payments", "billing"), (worker.NamespaceName, worker.OwnerTeam));
    }

    [Fact]
    public void A_second_worker_for_one_namespace_is_refused()
    {
        var builder = new ActaBuilder(new ServiceCollection());
        builder.AddWorker<PaymentsManifest>().AddWorker<OtherPaymentsManifest>();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.Workers);

        Assert.Contains("A worker for namespace 'payments' is already registered", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddWorker_refuses_a_namespace_a_hand_written_manifest_declares_that_no_worker_could_run_in()
    {
        var builder = new ActaBuilder(new ServiceCollection());
        builder.AddWorker<InvalidManifest>();

        Assert.ThrowsAny<ArgumentException>(() => builder.Workers);
    }

    [Fact]
    public void A_generated_call_and_an_input_enqueue_with_no_registration()
    {
        var routing = new JobRequestRouting(ScriptedSession.Unreachable.GetRequiredService<IJobPayloadSerializerRegistry>());

        var called = routing.FromCall(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), null);
        var typed = routing.FromInput(new AddNumbers(1, 2), null);

        Assert.Equal((TestJobsManifest.Descriptors.JobNamespace, "add-numbers"), (called.JobNamespace, called.JobName));
        Assert.Equal((TestJobsManifest.Descriptors.JobNamespace, "add-numbers"), (typed.JobNamespace, typed.JobName));
    }

    [Fact]
    public void A_namespace_option_sends_a_generated_call_to_the_same_named_job_there()
    {
        var routing = new JobRequestRouting(ScriptedSession.Unreachable.GetRequiredService<IJobPayloadSerializerRegistry>());
        var options = new JobEnqueueOptionsBuilder().JobNamespace("billing").Build();

        var request = routing.FromCall(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), options);

        Assert.Equal(("billing", "add-numbers"), (request.JobNamespace, request.JobName));
    }

    [Fact]
    public void An_input_no_job_takes_is_refused_with_the_generated_call()
    {
        var routing = new JobRequestRouting(ScriptedSession.Unreachable.GetRequiredService<IJobPayloadSerializerRegistry>());

        var ex = Assert.Throws<InvalidOperationException>(() => routing.FromInput(new UnknownInput(1), null));

        Assert.Contains("Enqueue with the job's generated call", ex.Message, StringComparison.Ordinal);
    }

    private sealed class PaymentsManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("payments", []);
    }

    private sealed class OtherPaymentsManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("payments", []);
    }

    private sealed class InvalidManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("Not Kebab!", []);
    }
}

using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// <c>IActaBuilder.OverrideNamespace</c>: in one container a manifest's jobs live under the name it gives, for its worker,
/// its generated calls and its inputs, whichever of the two calls comes first. Every other loaded manifest keeps the
/// namespace it declares, a call's own namespace option wins over both, and the name is held to the namespace rule.
/// </summary>
public sealed class OverrideNamespaceTests
{
    private sealed record Charge(int Cents);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_overridden_worker_runs_under_the_override_whichever_call_comes_first(bool overrideFirst)
    {
        var builder = new ActaBuilder(new ServiceCollection());

        if (overrideFirst)
        {
            builder.OverrideNamespace<TestJobsManifest>("billing-7f").AddWorker<TestJobsManifest>();
        }
        else
        {
            builder.AddWorker<TestJobsManifest>().OverrideNamespace<TestJobsManifest>("billing-7f");
        }

        Assert.Equal("billing-7f", Assert.Single(builder.Workers).NamespaceName);
        // Once: a worker's manifest that is also overridden is one manifest to route by.
        Assert.Equal([(typeof(TestJobsManifest), "billing-7f")], builder.Held.Select(h => (h.Manifest, h.JobNamespace)));
    }

    // Two manifests that declare one namespace run side by side once one is overridden; two overridden to one are refused.
    [Fact]
    public void Two_workers_are_refused_by_the_namespaces_they_run_in()
    {
        var apart = new ActaBuilder(new ServiceCollection());
        apart.AddWorker<PaymentsManifest>().AddWorker<OtherPaymentsManifest>().OverrideNamespace<OtherPaymentsManifest>("payments-eu");
        var together = new ActaBuilder(new ServiceCollection());
        together
            .OverrideNamespace<PaymentsManifest>("payments-eu")
            .OverrideNamespace<OtherPaymentsManifest>("payments-eu")
            .AddWorker<PaymentsManifest>()
            .AddWorker<OtherPaymentsManifest>();

        Assert.Equal(["payments", "payments-eu"], apart.Workers.Select(w => w.NamespaceName));
        var ex = Assert.Throws<InvalidOperationException>(() => together.Workers);
        Assert.Contains("A worker for namespace 'payments-eu' is already registered", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_generated_call_and_an_input_of_the_overridden_manifest_enqueue_under_the_override()
    {
        using var services = Services(acta => acta.OverrideNamespace<TestJobsManifest>("billing-7f"));
        var routing = services.GetRequiredService<JobRequestRouting>();

        var called = routing.FromCall(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), null);
        var typed = routing.FromInput(new AddNumbers(1, 2), null);

        Assert.Equal(("billing-7f", "add-numbers"), (called.JobNamespace, called.JobName));
        Assert.Equal(("billing-7f", "add-numbers"), (typed.JobNamespace, typed.JobName));
    }

    // A container that overrides one manifest still routes every other loaded manifest by the namespace it declares.
    [Fact]
    public void A_loaded_manifest_the_container_does_not_override_keeps_its_declared_namespace()
    {
        using var services = Services(acta => acta.OverrideNamespace<ChargesManifest>("payments-7f"));
        var routing = services.GetRequiredService<JobRequestRouting>();
        var declared = TestJobsManifest.Descriptors.JobNamespace;

        var loadedCall = routing.FromCall(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), null);
        var loadedInput = routing.FromInput(new AddNumbers(1, 2), null);
        var overriddenCall = routing.FromCall(
            new JobCall<Charge>(new JobContract("payments", "charge", JobPayloadFormat.Json), new(5)),
            null
        );
        var overriddenInput = routing.FromInput(new Charge(5), null);

        Assert.Equal((declared, declared), (loadedCall.JobNamespace, loadedInput.JobNamespace));
        Assert.Equal(("payments-7f", "payments-7f"), (overriddenCall.JobNamespace, overriddenInput.JobNamespace));
    }

    [Fact]
    public void A_namespace_option_wins_over_an_override()
    {
        using var services = Services(acta => acta.OverrideNamespace<TestJobsManifest>("billing-7f"));
        var options = new JobEnqueueOptionsBuilder().JobNamespace("audit").Build();

        var request = services.GetRequiredService<JobRequestRouting>().FromCall(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), options);

        Assert.Equal(("audit", "add-numbers"), (request.JobNamespace, request.JobName));
    }

    [Fact]
    public void The_same_override_again_changes_nothing_and_another_is_refused_naming_both()
    {
        var builder = new ActaBuilder(new ServiceCollection());
        builder
            .OverrideNamespace<TestJobsManifest>("billing-7f")
            .OverrideNamespace<TestJobsManifest>(" Billing-7F ")
            .AddWorker<TestJobsManifest>();

        var ex = Assert.Throws<InvalidOperationException>(() => builder.OverrideNamespace<TestJobsManifest>("billing-8a"));

        Assert.Equal("billing-7f", Assert.Single(builder.Workers).NamespaceName);
        Assert.Contains("'billing-7f'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'billing-8a'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sys")]
    [InlineData("sys.audit")]
    [InlineData("Not Kebab!")]
    [InlineData("")]
    public void A_reserved_or_malformed_name_is_refused_as_any_namespace_is(string name)
    {
        var builder = new ActaBuilder(new ServiceCollection());

        var refused = Assert.Throws<ArgumentException>(() => builder.OverrideNamespace<TestJobsManifest>(name));

        Assert.Equal(Assert.Throws<ArgumentException>(() => new JobEnqueueOptionsBuilder().JobNamespace(name)).Message, refused.Message);
    }

    private static ServiceProvider Services(Action<IActaBuilder> configure) =>
        new ScriptedSession(static call => throw new NotSupportedException(call.Stem)).Services(configure);

    private sealed class PaymentsManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("payments", []);
    }

    private sealed class OtherPaymentsManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } = new("payments", []);
    }

    /// <summary>A hand-written manifest whose one job takes an input no loaded manifest's job takes.</summary>
    private sealed class ChargesManifest : IJobManifest
    {
        public static JobDescriptorManifest Descriptors { get; } =
            new(
                "payments",
                [
                    TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "add-numbers") with
                    {
                        JobName = "charge",
                        InputType = typeof(Charge),
                    },
                ]
            );
    }
}

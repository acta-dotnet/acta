using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// JobRouteRegistry contract: an input type routes to the one job that takes it, a manifest added twice under one
/// namespace is one route, an unknown type is refused with a pointer at the generated call, an ambiguous type's refusal
/// leads with the generated call, and a generated call goes where its manifest is held.
/// </summary>
public sealed class JobRouteRegistryTests
{
    private sealed record PingInput(int N);

    [Fact]
    public void An_input_routes_to_the_one_job_that_takes_it()
    {
        var route = Routes(("payments", [Descriptor("ping", typeof(PingInput))])).Resolve(typeof(PingInput), namespaceHint: null);

        Assert.Equal(("payments", "ping"), (route.Namespace, route.JobName));
    }

    [Fact]
    public void A_manifest_held_twice_under_one_namespace_is_one_route()
    {
        var manifest = new JobDescriptorManifest("payments", [Descriptor("ping", typeof(PingInput))]);
        var routes = JobRouteRegistry.Empty.With("payments", manifest).With("payments", manifest);

        Assert.Equal("payments", routes.Resolve(typeof(PingInput), namespaceHint: null).Namespace);
    }

    [Fact]
    public void An_unknown_input_type_is_refused_with_the_generated_call_and_the_raw_path()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => JobRouteRegistry.Empty.Resolve(typeof(PingInput), null));

        Assert.Equal(
            $"No job in this process takes input type '{typeof(PingInput).FullName}'. Enqueue with the job's generated call, "
                + "which names the job, or use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    // A namespace option cannot tell apart two jobs of one namespace, so the advice leaves it out.
    [Fact]
    public void Two_jobs_in_one_namespace_advise_the_generated_call_and_not_the_namespace()
    {
        var routes = Routes(("payments", [Descriptor("ping", typeof(PingInput)), Descriptor("pong", typeof(PingInput))]));

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(PingInput), null));

        Assert.Equal(
            $"Input type '{typeof(PingInput).FullName}' maps to multiple jobs in namespace 'payments' (ping, pong). Enqueue with "
                + "the job's generated call, which names the job, or use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    [Fact]
    public void Two_jobs_in_two_namespaces_advise_the_generated_call_then_the_namespace_then_the_raw_path()
    {
        var routes = Routes(("payments", [Descriptor("ping", typeof(PingInput))]), ("billing", [Descriptor("pong", typeof(PingInput))]));

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(PingInput), null));

        Assert.Equal(
            $"Input type '{typeof(PingInput).FullName}' maps to multiple jobs (payments/ping, billing/pong). Enqueue with the "
                + "job's generated call, which names the job. Otherwise set JobEnqueueOptions.JobNamespace to pick one "
                + "namespace, or use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    [Fact]
    public void One_job_in_two_namespaces_advises_the_namespace_since_the_generated_call_alone_cannot_pick()
    {
        var routes = Routes(("payments", [Descriptor("ping", typeof(PingInput))]), ("billing", [Descriptor("ping", typeof(PingInput))]));

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(PingInput), null));

        Assert.Equal(
            $"Input type '{typeof(PingInput).FullName}' maps to multiple jobs (payments/ping, billing/ping). Set "
                + "JobEnqueueOptions.JobNamespace to pick one namespace, with the input or with the job's generated call, or "
                + "use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    [Fact]
    public void A_namespace_hint_picks_the_one_job_of_that_namespace()
    {
        var routes = Routes(("payments", [Descriptor("ping", typeof(PingInput))]), ("billing", [Descriptor("pong", typeof(PingInput))]));

        var route = routes.Resolve(typeof(PingInput), namespaceHint: "billing");

        Assert.Equal(("billing", "pong"), (route.Namespace, route.JobName));
    }

    [Fact]
    public void A_namespace_hint_naming_a_namespace_with_two_jobs_answers_the_within_namespace_advice()
    {
        var routes = Routes(
            ("payments", [Descriptor("ping", typeof(PingInput)), Descriptor("pong", typeof(PingInput))]),
            ("billing", [Descriptor("ping", typeof(PingInput))])
        );

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(PingInput), "payments"));

        Assert.Equal(
            $"Input type '{typeof(PingInput).FullName}' maps to multiple jobs in namespace 'payments' (ping, pong). Enqueue with "
                + "the job's generated call, which names the job, or use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    [Fact]
    public void Several_no_input_jobs_in_one_namespace_are_named_as_sharing_NoInput()
    {
        var routes = Routes(("payments", [Descriptor("sweep", typeof(NoInput)), Descriptor("reap", typeof(NoInput))]));

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(NoInput), null));

        Assert.Equal(
            "Input type 'Acta.NoInput' maps to multiple jobs in namespace 'payments' (sweep, reap): several no-input jobs share "
                + "NoInput. Enqueue with the job's generated call, which names the job, or use the raw EnqueueJobRequest path.",
            ex.Message
        );
    }

    [Fact]
    public void A_generated_call_goes_where_its_manifest_is_held_and_to_its_own_namespace_otherwise()
    {
        var manifest = new JobDescriptorManifest("payments", [Descriptor("ping", typeof(PingInput))]);
        var routes = JobRouteRegistry.Empty.With("payments-7f3a", manifest);

        Assert.Equal("payments-7f3a", routes.Bind("payments", "ping"));
        Assert.Equal("billing", routes.Bind("billing", "ping"));
    }

    [Fact]
    public void A_generated_call_of_a_manifest_held_under_two_namespaces_asks_for_the_namespace()
    {
        var manifest = new JobDescriptorManifest("payments", [Descriptor("ping", typeof(PingInput))]);
        var routes = JobRouteRegistry.Empty.With("eu", manifest).With("us", manifest);

        var ex = Assert.Throws<InvalidOperationException>(() => routes.Bind("payments", "ping"));

        Assert.Equal(
            "Job 'ping' is registered in multiple namespaces (eu, us). Set JobEnqueueOptions.JobNamespace to disambiguate.",
            ex.Message
        );
    }

    [Fact]
    public void Two_manifests_that_declare_one_namespace_are_bound_each_by_its_own_jobs()
    {
        var first = new JobDescriptorManifest("default", [Descriptor("alpha", typeof(PingInput))]);
        var second = new JobDescriptorManifest("default", [Descriptor("beta", typeof(PingInput))]);
        var unheld = new JobDescriptorManifest("default", [Descriptor("gamma", typeof(PingInput))]);
        var routes = JobRouteRegistry.Empty.With("ns-a", first).With("ns-b", second);

        Assert.Equal("ns-a", routes.Bind(first.JobNamespace, "alpha"));
        Assert.Equal("ns-b", routes.Bind(second.JobNamespace, "beta"));
        Assert.Equal("default", routes.Bind(unheld.JobNamespace, "gamma"));
    }

    [Fact]
    public void A_job_two_manifests_declare_with_different_types_leaves_a_typed_read_nothing_to_check()
    {
        var routes = JobRouteRegistry
            .Empty.With("default", new JobDescriptorManifest("default", [Descriptor("sync", typeof(PingInput))]))
            .With("default", new JobDescriptorManifest("default", [Descriptor("sync", typeof(string))]));

        Assert.Null(routes.Find("default", "sync"));
    }

    [Fact]
    public void A_job_two_manifests_declare_with_different_formats_is_two_routes()
    {
        var bytes = Descriptor("upload", typeof(PingInput)) with { InputPayloadFormat = JobPayloadFormat.Bytes };
        var routes = JobRouteRegistry
            .Empty.With("default", new JobDescriptorManifest("default", [Descriptor("upload", typeof(PingInput))]))
            .With("default", new JobDescriptorManifest("default", [bytes]));

        Assert.Equal(2, routes.RoutesTaking(typeof(PingInput)).Count);
        Assert.Throws<InvalidOperationException>(() => routes.Resolve(typeof(PingInput), namespaceHint: null));
    }

    /// <summary>A registry holding each manifest under the namespace it declares.</summary>
    private static JobRouteRegistry Routes(params (string Namespace, JobDescriptor[] Descriptors)[] manifests) =>
        manifests.Aggregate(JobRouteRegistry.Empty, (routes, m) =>
            routes.With(m.Namespace, new JobDescriptorManifest(m.Namespace, [.. m.Descriptors]))
        );

    private static JobDescriptor Descriptor(string jobName, Type inputType) =>
        new(
            JobName: jobName,
            HandlerType: typeof(object),
            MethodName: "Handle",
            InputType: inputType,
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Bulk,
            MaxAttempts: 1,
            EventRecording: default,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

internal sealed record Receipt(string Number);

/// <summary>A type System.Text.Json refuses to build metadata for: both properties are <c>total</c> in JSON.</summary>
internal sealed class ClashingReceipt
{
    public int Total { get; init; }

    [JsonPropertyName("total")]
    public int Sum { get; init; }
}

internal sealed record UnresolvableReceipt;

/// <summary>The context of a host that registered one receipt and not the others.</summary>
[JsonSerializable(typeof(ClashingReceipt))]
internal sealed partial class ReceiptJsonContext : JsonSerializerContext;

internal sealed class ThrowingResolver : IJsonTypeInfoResolver
{
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) =>
        type == typeof(UnresolvableReceipt) ? throw new JsonException("the receipt cannot be resolved") : null;
}

internal static class JsonMetadataProbes
{
    /// <summary>How often a job's step body or variable factory ran, per job id.</summary>
    public static readonly ConcurrentDictionary<long, int> Invocations = new();

    /// <summary>Gives a host the JSON serializer that has no metadata for <see cref="Receipt"/>.</summary>
    public static void AddSerializer(IServiceCollection services)
    {
        // Read-only, as the options behind UseJsonPayloads are.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(new ThrowingResolver(), ReceiptJsonContext.Default),
        };
        options.MakeReadOnly();
        services.AddSingleton<IJobPayloadSerializer>(new JsonJobPayloadSerializer(options));
    }

    public static Task RunStepAsync<TResult>(JobContext ctx, TResult result, bool atMostOnce) =>
        ctx.RunStepAsync("charge", step => Task.FromResult(Made(ctx, result)), atMostOnce);

    public static Task GetOrSetVariableAsync(JobContext ctx) => ctx.GetOrSetVariableAsync("receipt", () => Made(ctx, new Receipt("r-1")));

    private static T Made<T>(JobContext ctx, T value)
    {
        Invocations.AddOrUpdate(ctx.JobId, 1, static (_, n) => n + 1);
        return value;
    }
}

/// <summary>Spec-local manifest of the probes, whose default budget has attempts left after a failed one.</summary>
public sealed class JsonMetadataManifest : IJobManifest
{
    public const string StepProbe = "json-metadata-step";
    public const string AtMostOnceProbe = "json-metadata-at-most-once";
    public const string ClashingProbe = "json-metadata-clashing";
    public const string ThrowingProbe = "json-metadata-throwing";
    public const string VariableProbe = "json-metadata-variable";

    public static JobDescriptorManifest Descriptors { get; } =
        new(
            "default",
            [
                Probe(StepProbe, ctx => JsonMetadataProbes.RunStepAsync(ctx, new Receipt("r-1"), atMostOnce: false)),
                Probe(AtMostOnceProbe, ctx => JsonMetadataProbes.RunStepAsync(ctx, new Receipt("r-1"), atMostOnce: true)),
                Probe(ClashingProbe, ctx => JsonMetadataProbes.RunStepAsync<ClashingReceipt?>(ctx, null, atMostOnce: true)),
                Probe(ThrowingProbe, ctx => JsonMetadataProbes.RunStepAsync<UnresolvableReceipt?>(ctx, null, atMostOnce: true)),
                Probe(VariableProbe, JsonMetadataProbes.GetOrSetVariableAsync),
            ]
        );

    private static JobDescriptor Probe(string name, Func<JobContext, Task> run) =>
        new(
            JobName: name,
            HandlerType: typeof(JsonMetadataProbes),
            MethodName: name,
            InputType: typeof(NoInput),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriority.Normal,
            MaxAttempts: 5,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.OnFailure,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Invoker: async (_, _, ctx, _) =>
            {
                await run(ctx);
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: static (_, _) => new NoInput(),
            SerializeResult: null
        );
}

/// <summary>
/// Conformance for a value whose type the JSON serializer has no metadata for, as under Native AOT when the host's context
/// lacks it: the step body or variable factory that would make it is not run, since its effect would happen and its
/// value be lost. A type whose metadata cannot be built is not refused: its body runs, and a null result is recorded.
/// </summary>
[ConformanceSpec(
    "step.json-metadata",
    "A type with no JSON metadata is refused before the work that makes it",
    Area = "Steps",
    Contract = "A step or a get-or-set variable whose type Acta's JSON serializer has no metadata for is refused before the body or factory runs, and is not retried."
)]
public sealed class StepJsonMetadataSpec : ActaRuntimeTestBase<ConformanceFixture, JsonMetadataManifest>
{
    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        JsonMetadataProbes.AddSerializer(services);
    }

    [Theory(DisplayName = "A step whose result type has no JSON metadata fails without a retry, names the type and does not run its body")]
    [InlineData(JsonMetadataManifest.StepProbe, typeof(Receipt))]
    [InlineData(JsonMetadataManifest.AtMostOnceProbe, typeof(Receipt), StepStatus.Failed)]
    public async Task A_step_result_without_metadata_is_refused_before_the_body(string probe, Type result, params StepStatus[] recorded)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.False(JsonMetadataProbes.Invocations.ContainsKey(enqueued.JobId));
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));
        Assert.Contains("Step 'charge' failed for good: its body was not run", failed.EventMessage, StringComparison.Ordinal);
        Assert.Contains($"'{result.FullName}'", failed.EventMessage, StringComparison.Ordinal);

        // An at-most-once step is left Failed, not started, so a restart is not answered an unknown outcome.
        var steps = await Db.From<StepEntity>().Where(s => s.JobId == enqueued.JobId).ToListAsync(ct);
        Assert.Equal(recorded, steps.Select(s => s.Status));
    }

    [Theory(DisplayName = "A step whose result type's JSON metadata cannot be built runs its body once and records a null result as none")]
    [InlineData(JsonMetadataManifest.ClashingProbe)]
    [InlineData(JsonMetadataManifest.ThrowingProbe)]
    public async Task A_step_whose_metadata_cannot_be_built_runs_and_records_no_result(string probe)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, probe, JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(1, JsonMetadataProbes.Invocations[enqueued.JobId]);
        var step = Assert.Single(await Db.From<StepEntity>().Where(s => s.JobId == enqueued.JobId).ToListAsync(ct));
        Assert.Equal(StepStatus.Succeeded, step.Status);
        Assert.Equal(0, step.ResultFormatId);
        Assert.Null(step.Result);
    }

    [Fact(DisplayName = "A restart runs a refused at-most-once step once a build has the metadata")]
    public async Task A_restart_runs_a_refused_step_once_its_type_has_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, JsonMetadataManifest.AtMostOnceProbe, JobPayload.None),
            ct
        );
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        await using var build = BuildProvider<JsonMetadataManifest>("registered");
        var runtime = build.GetServices<WorkerRuntime>().Single();
        await CatalogTestOps.DeployAndStartAsync(build, runtime, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "type registered", ct: ct)).Action);

        Assert.Equal(RunOnceStatus.Succeeded, await runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, JsonMetadataProbes.Invocations[enqueued.JobId]);
    }

    [Fact(DisplayName = "A get-or-set variable whose type has no JSON metadata fails without a retry and does not run its factory")]
    public async Task A_variable_without_metadata_is_refused_before_the_factory()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, JsonMetadataManifest.VariableProbe, JobPayload.None),
            ct
        );

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.False(JsonMetadataProbes.Invocations.ContainsKey(enqueued.JobId));
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));
        Assert.Contains("the factory of variable 'receipt' was not run", failed.EventMessage, StringComparison.Ordinal);
        Assert.Contains($"'{typeof(Receipt).FullName}'", failed.EventMessage, StringComparison.Ordinal);
    }
}

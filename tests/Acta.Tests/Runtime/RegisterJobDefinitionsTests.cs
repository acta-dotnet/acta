using System.Collections.Immutable;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// <see cref="RegisterDefinitions"/>'s C#-side row building: the only remaining Backoff gate for
/// hand-authored <see cref="IJobManifest"/> descriptors, which bypass the source generator's
/// compile-time check. The exception fires before any DB call, so <c>db</c>/<c>dialect</c> are unused.
/// </summary>
public class RegisterDefinitionsTests
{
    private static JobDescriptor Desc(string name, string? backoff) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Bulk,
            MaxAttempts: 1,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        )
        {
            Backoff = backoff,
        };

    [Fact]
    public async Task Invalid_backoff_expression_fails_registration_fast()
    {
        var descriptors = ImmutableArray.Create(Desc("bad-job", "garbage"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            new RegisterDefinitionsHandler(null!, null!, null!, null!).HandleAsync(
                new RegisterDefinitionsCommand(1, descriptors, [], "test", new JobsOptions().Retention),
                TestContext.Current.CancellationToken
            )
        );

        Assert.Contains("bad-job", ex.Message);
        Assert.Contains("garbage", ex.Message);
    }

    [Fact]
    public async Task Backoff_over_max_length_fails_registration_fast()
    {
        var tooLong = "1s.." + new string('9', 100) + "s";
        var descriptors = ImmutableArray.Create(Desc("bad-length", tooLong));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            new RegisterDefinitionsHandler(null!, null!, null!, null!).HandleAsync(
                new RegisterDefinitionsCommand(1, descriptors, [], "test", new JobsOptions().Retention),
                TestContext.Current.CancellationToken
            )
        );

        Assert.Contains("bad-length", ex.Message);
    }
}

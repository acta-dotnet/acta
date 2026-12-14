using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// Registration-time bounds in <see cref="RegisterDefinitionsHandler"/>: a code-declared ExecutionTimeout past
/// CancelAfter's ceiling, a ConcurrencyLimit outside 1..1024, a malformed RateLimit or RateName, two
/// definitions disagreeing about the rate on a shared key, a non-ASCII or over-length RunbookUrl,
/// or over-length display text fails worker init with a named error, the same contract the operator
/// override gate holds, instead of a silent clamp at execution or a provider-specific write failure.
/// </summary>
public sealed class DefinitionRegistrationValidationTests
{
    private static JobDescriptor Descriptor(string name) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "Run",
            InputType: typeof(object),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: static async (_, _, _, _) =>
            {
                await Task.CompletedTask;
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: static (_, _) => new object(),
            SerializeResult: null
        );

    private static Task RegisterAsync(params JobDescriptor[] descriptors) => RegisterAsync([.. descriptors], []);

    private static Task RegisterAsync(JobDescriptor[] descriptors, StoredDefinitionContract[] stored)
    {
        var store = new DbSessionStub();
        return new RegisterDefinitionsHandler(store, null!, new ListDefinitionManifestsHandler(store)).HandleAsync(
            new RegisterDefinitionsCommand(1, [.. descriptors], stored, "test", new JobsOptions().Retention),
            TestContext.Current.CancellationToken
        );
    }

    /// <summary>A catalog row as <c>RegisterAsync</c> reads it back: its effective (override ?? declared) rate is
    /// all this gate looks at, so every other policy field is an arbitrary but valid placeholder.</summary>
    private static StoredDefinitionContract Stored(
        string name,
        string? effectiveRate,
        string? rateName = null,
        DefinitionStatusCode status = DefinitionStatusCode.Active
    ) =>
        new(
            DefinitionName: name,
            Contract: new DefinitionContract(
                "Input",
                null,
                JobPayloadFormat.None.Id,
                JobPayloadFormat.None.Name,
                0,
                JobPayloadFormat.NoneName
            ),
            DefinitionId: 1,
            DefinitionHash: "hash",
            Status: status,
            Effective: new EffectiveJobPolicy(
                JobPriorityCode.Normal,
                MaxAttempts: 3,
                ConcurrencyLimit: null,
                RateLimit: effectiveRate,
                RateName: rateName,
                Backoff: JobDefinitionRegistration.DefaultBackoffExpression,
                ExecutionTimeoutSeconds: JobDefinitionRegistration.DefaultExecutionTimeoutSeconds,
                DeadlineSeconds: 0,
                DeadlineBehavior: DeadlineBehaviorCode.Strict,
                JobRetentionSeconds: 3600,
                EventRecording: EventRecordingCode.Audit,
                AlertProfile: AlertProfileCode.None,
                FiringFailurePolicy: FiringFailurePolicyCode.Continue,
                ScheduledDelivery: ScheduledDeliveryCode.Permanent,
                AlertChannelName: null,
                RunbookUrl: null
            )
        );

    // Below one second the worker would arm no timeout at all; past the ceiling CancelAfter would throw after the claim.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(JobDefinitionRegistration.MaxExecutionTimeoutSeconds + 1)]
    public async Task An_execution_timeout_outside_one_second_to_the_CancelAfter_ceiling_fails_registration(int seconds)
    {
        var descriptor = Descriptor("slow") with { ExecutionTimeoutSeconds = seconds };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(descriptor));

        Assert.Contains("slow", ex.Message);
        Assert.Contains("ExecutionTimeout", ex.Message);
    }

    [Theory]
    [InlineData(EventRecordingCode.Unspecified)]
    [InlineData((EventRecordingCode)42)]
    public async Task A_recording_level_that_is_not_declarable_fails_registration(EventRecordingCode level)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("silent") with { EventRecording = level }));

        Assert.Contains("silent", ex.Message);
        Assert.Contains("EventRecording", ex.Message);
    }

    [Theory]
    [InlineData(JobPriorityCode.Unspecified)]
    [InlineData((JobPriorityCode)60)]
    public async Task A_priority_that_is_not_a_band_fails_registration(JobPriorityCode priority)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("unclaimed") with { Priority = priority }));

        Assert.Contains("unclaimed", ex.Message);
        Assert.Contains("Priority", ex.Message);
    }

    [Theory]
    [InlineData(AlertProfileCode.Unspecified)]
    [InlineData((AlertProfileCode)42)]
    public async Task An_alert_profile_that_is_not_declarable_fails_registration(AlertProfileCode profile)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("unheard") with { AlertProfile = profile }));

        Assert.Contains("unheard", ex.Message);
        Assert.Contains("AlertProfile", ex.Message);
    }

    [Theory]
    [InlineData(TenantRequirementCode.Unspecified)]
    [InlineData((TenantRequirementCode)42)]
    public async Task A_tenant_requirement_that_is_not_declarable_fails_registration(TenantRequirementCode requirement)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RegisterAsync(Descriptor("unruled") with { TenantRequirement = requirement })
        );

        Assert.Contains("unruled", ex.Message);
        Assert.Contains("TenantRequirement", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(JobDefinitionRegistration.MaxConcurrencyLimit + 1)]
    public async Task A_concurrency_limit_outside_the_band_fails_registration(int limit)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("hot") with { ConcurrencyLimit = limit }));

        Assert.Contains("hot", ex.Message);
        Assert.Contains("ConcurrencyLimit", ex.Message);
    }

    [Theory]
    [InlineData("https://rb/é")]
    [InlineData("https://rb/\U0001F600")]
    public async Task A_non_ascii_runbook_url_fails_registration(string url)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("linked") with { RunbookUrl = url }));

        Assert.Contains("RunbookUrl", ex.Message);
    }

    [Fact]
    public async Task Over_length_text_fails_registration_instead_of_being_cut()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RegisterAsync(Descriptor("url") with { RunbookUrl = "https://rb/" + new string('a', TextLimits.RunbookUrl) })
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RegisterAsync(Descriptor("name") with { DisplayName = new string('d', ActaTextLimits.DefinitionDisplayName + 1) })
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            RegisterAsync(Descriptor("desc") with { Description = new string('x', ActaTextLimits.DefinitionDescription + 1) })
        );
    }

    [Theory]
    [InlineData("10")]
    [InlineData("10/d")]
    [InlineData("0/s")]
    [InlineData("1001/s")]
    public async Task A_rate_limit_that_is_not_a_rate_fails_registration(string rateLimit)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("metered") with { RateLimit = rateLimit }));

        Assert.Contains("metered", ex.Message);
        Assert.Contains("RateLimit", ex.Message);
    }

    [Fact]
    public async Task A_rate_name_that_is_not_kebab_fails_registration()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            RegisterAsync(Descriptor("metered") with { RateLimit = "10/s", RateName = "Stripe Payments" })
        );

        Assert.Contains("RateName", ex.Message);
    }

    [Fact]
    public async Task A_lane_outside_the_lane_rule_fails_registration()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => RegisterAsync(Descriptor("laned") with { Lane = "has space" }));
    }

    [Fact]
    public async Task A_laned_definition_with_a_schedule_is_refused()
    {
        var scheduled = Descriptor("laned-tick") with
        {
            Lane = "orders",
            Schedules =
            [
                new ScheduleDescriptor(
                    "laned-tick",
                    "tick",
                    "0 * * * *",
                    null,
                    MisfireStrategyCode.Skip,
                    ScheduleExpressionKindCode.Cron,
                    null,
                    []
                ),
            ],
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(scheduled));

        Assert.Contains("lane", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("schedule", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Definitions_sharing_a_rate_name_must_declare_the_same_rate()
    {
        // One meter cannot run at two rates: whichever worker asked last would set the interval, so
        // the realized rate would depend on arrival order instead of on anything declared.
        var left = Descriptor("left") with { RateLimit = "10/s", RateName = "stripe" };
        var right = Descriptor("right") with { RateLimit = "5/s", RateName = "stripe" };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(left, right));

        Assert.Contains("left", ex.Message);
        Assert.Contains("right", ex.Message);
        Assert.Contains("stripe", ex.Message);
    }

    [Fact]
    public async Task A_default_meter_name_collides_with_another_definitions_rate_name()
    {
        // The meter is RateName ?? Name, so "stripe" and RateName = "stripe" are the same bucket even
        // though only one of them names it. Grouping on the declared key alone would miss this.
        var named = Descriptor("stripe") with { RateLimit = "1/s" };
        var keyed = Descriptor("charge-card") with { RateLimit = "100/s", RateName = "stripe" };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(named, keyed));

        Assert.Contains("stripe", ex.Message);
        Assert.Contains("charge-card", ex.Message);
    }

    [Fact]
    public async Task A_definition_joining_an_overridden_meter_must_declare_its_effective_rate()
    {
        // "left" is already in the catalog, overridden down to 1/s. "right" is new to the meter and
        // declares the bare code value (10/s), which is not what the meter is actually running at.
        var stored = new[] { Stored("left", effectiveRate: "1/s", rateName: "stripe") };
        var joining = Descriptor("right") with { RateLimit = "10/s", RateName = "stripe" };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync([joining], stored));

        Assert.Contains("right", ex.Message);
        Assert.Contains("stripe", ex.Message);
        Assert.Contains("1/s", ex.Message);
    }

    [Fact]
    public async Task A_definition_joining_an_overridden_meter_at_its_effective_rate_is_accepted()
    {
        var stored = new[] { Stored("left", effectiveRate: "1/s", rateName: "stripe") };
        var joining = Descriptor("right") with { RateLimit = "1/s", RateName = "stripe" };

        // The store fake rejects every call, so reaching it is the proof that the gate let it through.
        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync([joining], stored));
    }

    [Fact]
    public async Task A_retired_definition_does_not_hold_a_meter_at_its_rate_against_a_joining_definition()
    {
        var stored = new[] { Stored("left", effectiveRate: "1/s", rateName: "stripe", status: DefinitionStatusCode.Retired) };
        var joining = Descriptor("right") with { RateLimit = "10/s", RateName = "stripe" };

        // The store fake rejects every call, so reaching it is the proof that the gate let it through.
        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync([joining], stored));
    }

    [Fact]
    public async Task A_definitions_own_override_is_preserved_when_it_re_registers_alone()
    {
        // "left" is already in the catalog, overridden down to 1/s, and is the only stored row - so it
        // is not joining anything. Re-registering its unchanged code-declared rate (10/s) is not a
        // conflict with a meter it is the sole participant of.
        var stored = new[] { Stored("left", effectiveRate: "1/s") };
        var reregistering = Descriptor("left") with { RateLimit = "10/s" };

        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync([reregistering], stored));
    }

    [Fact]
    public async Task A_definition_with_no_rate_never_joins_a_meter()
    {
        // It never asks the meter anything, so sharing a bucket key with a metered definition is not
        // a disagreement about the rate.
        var unmetered = Descriptor("stripe");
        var metered = Descriptor("charge-card") with { RateLimit = "100/s", RateName = "stripe" };

        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync(unmetered, metered));
    }

    [Fact]
    public async Task Definitions_on_separate_rate_names_may_declare_different_rates()
    {
        var left = Descriptor("left") with { RateLimit = "10/s", RateName = "stripe" };
        var right = Descriptor("right") with { RateLimit = "5/s", RateName = "twilio" };

        // The store fake rejects every call, so reaching it is the proof that the gate let both through.
        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync(left, right));
    }

    [Fact]
    public async Task Values_at_the_bounds_pass_the_gate_and_reach_the_store()
    {
        var descriptor = Descriptor("edge") with
        {
            ExecutionTimeoutSeconds = JobDefinitionRegistration.MaxExecutionTimeoutSeconds,
            ConcurrencyLimit = JobDefinitionRegistration.MaxConcurrencyLimit,
            RateLimit = "1000/s",
            RateName = new string('r', JobDefinitionRegistration.MaxRateNameLength),
            RunbookUrl = new string('r', TextLimits.RunbookUrl),
            DisplayName = new string('d', ActaTextLimits.DefinitionDisplayName),
            Description = new string('x', ActaTextLimits.DefinitionDescription),
        };

        // The session stub rejects every call, so reaching it is the proof that the row was built.
        await Assert.ThrowsAsync<NotSupportedException>(() => RegisterAsync(descriptor));
    }

    public sealed record Größe(int Value);

    // A contract type is stored by its full name with generic arguments rendered the same way, never assembly-qualified.
    [Theory]
    [InlineData(typeof(int), "System.Int32")]
    [InlineData(typeof(Environment.SpecialFolder), "System.Environment+SpecialFolder")]
    [InlineData(typeof(int[,]), "System.Int32[,]")]
    [InlineData(typeof(Dictionary<string, int[]>), "System.Collections.Generic.Dictionary`2[System.String,System.Int32[]]")]
    [InlineData(typeof(List<int>[]), "System.Collections.Generic.List`1[System.Int32][]")]
    public void A_contract_type_name_carries_no_assembly_identity(Type type, string expected) =>
        Assert.Equal(expected, JobDefinitionRegistration.ContractOf(Descriptor("typed") with { InputType = type }).InputTypeName);

    [Fact]
    public void A_generic_contract_name_survives_a_version_bump_of_its_type_argument()
    {
        var before = typeof(List<>).MakeGenericType(LoadLineType("1.0.0.0"));
        var after = typeof(List<>).MakeGenericType(LoadLineType("2.0.0.0"));

        Assert.NotEqual(before.FullName, after.FullName);
        Assert.Equal(
            JobDefinitionRegistration.ContractOf(Descriptor("lines") with { InputType = before }),
            JobDefinitionRegistration.ContractOf(Descriptor("lines") with { InputType = after })
        );
    }

    [Fact]
    public async Task A_contract_type_named_in_any_script_passes_the_gate()
    {
        // The session stub rejects every call, so reaching it is the proof that the gate let it through.
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            RegisterAsync(Descriptor("sized") with { InputType = typeof(Größe), ResultType = typeof(List<Größe>) })
        );
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            RegisterAsync(Descriptor("lines") with { InputType = typeof(List<int>), ResultType = typeof(Dictionary<string, int>) })
        );
    }

    [Fact]
    public async Task A_contract_type_name_longer_than_its_column_fails_registration()
    {
        var nested = typeof(int);
        while (
            JobDefinitionRegistration.ContractOf(Descriptor("deep") with { InputType = nested }).InputTypeName.Length
            <= ActaTextLimits.DefinitionTypeName
        )
        {
            nested = typeof(List<>).MakeGenericType(nested);
        }

        var input = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("deep") with { InputType = nested }));
        var result = await Assert.ThrowsAsync<ArgumentException>(() => RegisterAsync(Descriptor("deeper") with { ResultType = nested }));

        Assert.Contains("input type \"System.Collections.Generic.List", input.Message);
        Assert.Contains($"at most {ActaTextLimits.DefinitionTypeName} characters", input.Message);
        Assert.Contains("result type", result.Message);
    }

    /// <summary>The same <c>Shop.Line</c> type compiled into an assembly of the given version, each in its own load context.</summary>
    private static Type LoadLineType(string version)
    {
        var compilation = CSharpCompilation.Create(
            "Shop",
            [
                CSharpSyntaxTree.ParseText(
                    $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")] namespace Shop {{ public sealed class Line {{ }} }}"
                ),
            ],
            [TestReferences.FromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();
        Assert.True(compilation.Emit(image).Success);
        image.Position = 0;
        return new AssemblyLoadContext(version, isCollectible: true).LoadFromStream(image).GetType("Shop.Line", throwOnError: true)!;
    }
}

using System.Collections.Immutable;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>The deploy's compare of a stored job's durable names with the next build's.</summary>
public sealed class DurableNameDriftTests
{
    private static DurableNameManifest Manifest(string names, string unknown = "") =>
        DurableNameManifest.Parse($$"""{"manifest":1,"names":[{{names}}],"unknown":[{{unknown}}]}""");

    private const string ChargeCard = """{"guard":"at-most-once","kind":"step","name":"charge-card"}""";
    private const string Charge = """{"guard":"at-most-once","kind":"step","name":"charge"}""";
    private const string Approved = """{"kind":"signal","name":"approved"}""";

    private static JobDescriptor Descriptor(string name, string durableNames) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(object),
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
        )
        {
            DurableNames = durableNames,
        };

    private static string[] Lines(DurableNameDrift drift) => [.. drift.Changes.Select(c => $"{c.Change} {c.Kind} {c.Name}")];

    [Fact]
    public void An_added_name_is_reported_and_proves_no_removal()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest($"{Approved},{ChargeCard}"))!;

        Assert.Equal(["added signal approved"], Lines(drift));
        Assert.False(drift.RemovalProven);
    }

    [Fact]
    public void A_removed_name_of_a_kind_the_build_read_in_full_is_a_proven_removal()
    {
        var drift = DurableNameDrift.Compare("job", Manifest($"{Approved},{ChargeCard}"), Manifest(ChargeCard))!;

        Assert.Equal(["removed signal approved"], Lines(drift));
        Assert.True(drift.RemovalProven);
    }

    [Fact]
    public void A_rename_is_a_removal_and_an_addition()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest(Charge))!;

        Assert.Equal(["removed step charge-card", "added step charge"], Lines(drift));
        Assert.True(drift.RemovalProven);
    }

    [Fact]
    public void A_changed_guard_is_reported_with_both_guards_and_proves_no_removal()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest("""{"kind":"step","name":"charge-card"}"""))!;

        var change = Assert.Single(drift.Changes);
        Assert.Equal((DurableNameChange.Guard, "at-most-once", "none"), (change.Change, change.StoredGuard, change.BuildGuard));
        Assert.False(drift.RemovalProven);
    }

    [Fact]
    public void A_removal_in_a_kind_the_build_could_not_read_is_reported_unproven_with_the_kind()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest(Charge, "\"step\""))!;

        Assert.Equal(["removed step charge-card", "added step charge"], Lines(drift));
        Assert.Equal(["step"], drift.Unknown);
        Assert.False(drift.RemovalProven);
    }

    [Fact]
    public void A_removal_proven_by_the_build_stands_when_the_stored_side_could_not_read_the_kind()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard, "\"step\""), Manifest(Charge))!;

        Assert.Equal(["step"], drift.Unknown);
        Assert.True(drift.RemovalProven);
    }

    [Fact]
    public void The_same_names_and_unknown_kinds_are_no_drift()
    {
        Assert.Null(
            DurableNameDrift.Compare(
                "job",
                Manifest($"{Approved},{ChargeCard}", "\"variable\""),
                Manifest($"{Approved},{ChargeCard}", "\"variable\"")
            )
        );
    }

    [Fact]
    public void The_same_names_with_another_unknown_kind_report_the_kind_and_no_change()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest(ChargeCard, "\"timer\""))!;

        Assert.Empty(drift.Changes);
        Assert.Equal(["timer"], drift.Unknown);
    }

    [Fact]
    public void A_stored_text_that_is_not_a_manifest_reads_as_every_kind_unknown_and_proves_nothing()
    {
        var drift = DurableNameDrift.Compare("job", DurableNameManifest.Parse("""{"manifest":2,"names":[]}"""), Manifest(Charge))!;

        Assert.Equal(["added step charge"], Lines(drift));
        Assert.Equal(["child", "signal", "step", "timer", "variable"], drift.Unknown);
        Assert.False(drift.RemovalProven);
    }

    // A job the build does not declare keeps its stored manifest, and Acta's own sys. jobs are not compared.
    [Fact]
    public void Detect_compares_only_the_declared_jobs_and_never_a_system_job()
    {
        var stored = new Dictionary<string, string>
        {
            ["sys.retention"] = DurableNameManifest.AllUnknown,
            ["undeclared"] = """{"manifest":1,"names":[{"kind":"step","name":"gone"}],"unknown":[]}""",
            ["renamed"] = """{"manifest":1,"names":[{"kind":"step","name":"old"}],"unknown":[]}""",
        };
        ImmutableArray<JobDescriptor> build =
        [
            Descriptor("sys.retention", $$"""{"manifest":1,"names":[{{Charge}}],"unknown":[]}"""),
            Descriptor("renamed", """{"manifest":1,"names":[{"kind":"step","name":"new"}],"unknown":[]}"""),
        ];

        var drift = Assert.Single(DurableNameDrift.Detect(stored, build));

        Assert.Equal("renamed", drift.JobName);
        Assert.Equal(["removed step old", "added step new"], Lines(drift));
    }

    [Fact]
    public void The_summary_lists_each_jobs_changes_and_leaves_out_a_job_with_none()
    {
        DurableNameDrift renamed = DurableNameDrift.Compare("send-invoice", Manifest(ChargeCard), Manifest(Charge))!;
        DurableNameDrift unknownOnly = DurableNameDrift.Compare("receipt", Manifest(ChargeCard), Manifest(ChargeCard, "\"timer\""))!;

        Assert.Equal("send-invoice: removed step charge-card, added step charge", DurableNameDrift.Summary([renamed, unknownOnly]));
        Assert.Null(DurableNameDrift.Summary([unknownOnly]));
    }
}

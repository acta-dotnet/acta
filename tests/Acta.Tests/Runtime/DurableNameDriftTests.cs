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
            Priority: JobPriority.Bulk,
            MaxAttempts: 1,
            EventRecording: default,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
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

    /// <summary>
    /// Stored guards, then the build's. Any other pair is reported only: a guard a manifest could not read may be
    /// either, so at-most-once to unknown proves nothing.
    /// </summary>
    private static readonly (string Stored, string Build)[] LostGuards =
    [
        ("at-most-once", "none"),
        ("at-most-once", "none/at-most-once"),
        ("at-most-once", "none/unknown"),
        ("at-most-once", "none/at-most-once/unknown"),
        ("none/at-most-once", "none"),
        ("at-most-once/unknown", "none"),
        ("none/at-most-once/unknown", "none"),
    ];

    public static TheoryData<string, string, bool> EveryPairOfGuards()
    {
        string[] sets =
        [
            "none",
            "at-most-once",
            "unknown",
            "none/at-most-once",
            "none/unknown",
            "at-most-once/unknown",
            "none/at-most-once/unknown",
        ];
        var pairs = new TheoryData<string, string, bool>();
        foreach (var (stored, build) in sets.SelectMany(stored => sets.Select(build => (stored, build))))
        {
            pairs.Add(stored, build, LostGuards.Contains((stored, build)));
        }

        // A guard written twice counts once, and a word this build does not know proves nothing.
        pairs.Add("at-most-once/at-most-once", "none/unknown", true);
        pairs.Add("none/at-most-once", "none/none", true);
        pairs.Add("at-most-once", "nonesuch", false);
        pairs.Add("not-at-most-once", "none", false);

        return pairs;
    }

    /// <summary>The step <c>charge-card</c> called once under each guard of <paramref name="guards"/>, in the manifest's order.</summary>
    private static string ChargeCardUnder(string guards) =>
        string.Join(
            ",",
            guards
                .Split('/')
                .Select(guard =>
                    guard == "none"
                        ? """{"kind":"step","name":"charge-card"}"""
                        : $$"""{"guard":"{{guard}}","kind":"step","name":"charge-card"}"""
                )
        );

    [Theory]
    [MemberData(nameof(EveryPairOfGuards))]
    public void Only_a_guard_change_that_proves_a_lost_guard_is_refusable(string stored, string build, bool lost)
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCardUnder(stored)), Manifest(ChargeCardUnder(build)));

        if (stored == build)
        {
            Assert.Null(drift);
            return;
        }

        var change = Assert.Single(drift!.Changes);
        Assert.Equal((DurableNameChange.Guard, stored, build), (change.Change, change.StoredGuard, change.BuildGuard));
        Assert.Equal((lost, lost), (change.WeakensGuard, drift.Refusable));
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

    // The step's own entries prove the loss, whatever other step name the build could not read.
    [Fact]
    public void A_lost_guard_is_refusable_where_the_build_could_not_read_every_step_name()
    {
        var drift = DurableNameDrift.Compare("job", Manifest(ChargeCard), Manifest(ChargeCardUnder("none"), "\"step\""))!;

        Assert.True(drift.Refusable);
        Assert.False(drift.RemovalProven);
    }

    [Theory]
    [InlineData("""{"manifest":2,"names":[]}""")]
    [InlineData("""{"manifest":1,"names":[{"guard":null,"kind":"step","name":"charge-card"}],"unknown":[]}""")]
    public void A_stored_text_that_is_not_a_manifest_reads_as_every_kind_unknown_and_proves_nothing(string text)
    {
        var drift = DurableNameDrift.Compare("job", DurableNameManifest.Parse(text), Manifest(Charge))!;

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
        DurableNameDrift unguarded = DurableNameDrift.Compare("refund", Manifest(ChargeCard), Manifest(ChargeCardUnder("none")))!;
        DurableNameDrift guarded = DurableNameDrift.Compare("ship", Manifest(ChargeCardUnder("none")), Manifest(ChargeCard))!;

        Assert.Equal(
            "send-invoice: removed step charge-card, added step charge; refund: weakened step charge-card; ship: guard step charge-card",
            DurableNameDrift.Summary([renamed, unknownOnly, unguarded, guarded])
        );
        Assert.Null(DurableNameDrift.Summary([unknownOnly]));
    }
}

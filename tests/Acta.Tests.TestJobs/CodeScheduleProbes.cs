using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>Default-constructible DTO for code-first schedule registration tests.</summary>
public sealed record CodeScheduleDefaultDto
{
    public int BatchSize { get; init; } = 42;
}

/// <summary>Default-constructible DTO for per-occurrence code-first schedule tests.</summary>
public sealed record CodeSchedulePerOccurrenceDto
{
    public string Tag { get; init; } = "nightly";
}

/// <summary>Data-less marker record (none payload format) for typed code-first schedule tests.</summary>
public sealed record CodeScheduleMarker;

/// <summary>Positional record without a parameterless constructor; cannot be scheduled.</summary>
public sealed record CodeScheduleNonConstructible(string RequiredArg);

/// <summary>Default-constructible DTO kept unscheduled to verify definitions.default_input stays empty.</summary>
public sealed record CodeScheduleUnusedDto
{
    public int Value { get; init; } = 7;
}

/// <summary>
/// Probe handlers compiled by <c>Acta.Generators</c> so code-first <c>IWorkerBuilder.AddSchedule</c> tests run against
/// real generated descriptors, default-input factories, and serializers.
/// </summary>
public static class CodeScheduleProbes
{
    public static readonly ConcurrentQueue<int> SeenBatchSizes = new();
    public static readonly ConcurrentQueue<string> SeenTags = new();

    [Job("code-schedule-dto", ScheduledDelivery = ScheduledDelivery.Permanent)]
    public static Task RunDto(CodeScheduleDefaultDto input, CancellationToken ct)
    {
        SeenBatchSizes.Enqueue(input.BatchSize);
        return Task.CompletedTask;
    }

    [Job("code-schedule-per-occurrence", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
    public static Task RunPerOccurrence(CodeSchedulePerOccurrenceDto input, CancellationToken ct)
    {
        SeenTags.Enqueue(input.Tag);
        return Task.CompletedTask;
    }

    [Job("code-schedule-mixed")]
    [Schedule("from-attr", "0 0 * * *")]
    public static Task RunMixed(CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-marker")]
    public static Task RunMarker(CodeScheduleMarker input, CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-no-ctor")]
    public static Task RunNoCtor(CodeScheduleNonConstructible input, CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-unused")]
    public static Task RunUnused(CodeScheduleUnusedDto input, CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-laned", Lane = "priority")]
    public static Task RunLaned(CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-tenant", TenantRequirement = TenantRequirement.Required)]
    public static Task RunTenant(CancellationToken ct) => Task.CompletedTask;

    [Job("code-schedule-deadline", Deadline = "30m", ScheduledDelivery = ScheduledDelivery.Permanent)]
    public static Task RunDeadline(CancellationToken ct) => Task.CompletedTask;
}

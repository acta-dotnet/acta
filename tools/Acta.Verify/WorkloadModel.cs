using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Acta.Verify;

/// <summary>
/// What a trial's trees hold in total: descendants, those that succeeded, committed steps, and the durable writes their
/// handlers leave behind. Open manual alerts and held handler locks are leaks: the model holds none.
/// </summary>
internal readonly record struct TreeTotals(
    long Descendants,
    long Succeeded,
    long Steps,
    long Variables,
    long Progress,
    long Notes,
    long ResolvedAlerts,
    long OpenAlerts,
    long HeldLocks
)
{
    public static TreeTotals operator +(TreeTotals a, TreeTotals b) =>
        new(
            a.Descendants + b.Descendants,
            a.Succeeded + b.Succeeded,
            a.Steps + b.Steps,
            a.Variables + b.Variables,
            a.Progress + b.Progress,
            a.Notes + b.Notes,
            a.ResolvedAlerts + b.ResolvedAlerts,
            a.OpenAlerts + b.OpenAlerts,
            a.HeldLocks + b.HeldLocks
        );
}

internal static class WorkloadModel
{
    private static readonly string[] EffectStep = ["effect=void"];
    private static readonly string[] AlertSteps = ["alert-raise=void", "alert-resolve=1"];
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private static readonly ConcurrentDictionary<WorkInput, TreeTotals> Shapes = new();

    /// <summary>What a charge comes to when a kill interrupts its effect: Failed, no result, the effect step uncommitted.</summary>
    public static ExpectedOutcome InterruptedCharge(ExpectedOutcome charge) =>
        charge with
        {
            Status = "Failed",
            Result = null,
            Steps = ["effect=uncommitted"],
        };

    public static ExpectedOutcome[] Expected(IEnumerable<WorkInput> inputs)
    {
        List<ExpectedOutcome> expected = [];
        foreach (var input in inputs)
        {
            Add(input, null, "verify");
        }
        return [.. expected];

        void Add(WorkInput input, string? parent, string jobNamespace)
        {
            expected.Add(Outcome(input, parent, jobNamespace));
            for (var i = 0; i < input.Children; i++)
            {
                Add(
                    new(
                        $"{input.Key}/child-{i}",
                        Children: input.Depth > 1 ? 3 : 0,
                        Depth: Math.Max(0, input.Depth - 1),
                        Poison: input.PartialFailure && i == 0
                    ),
                    input.Key,
                    input.ChildNamespace
                );
            }
            for (var c = 0; c < input.CallChildren; c++)
            {
                Add(new($"{input.Key}/call-{c}", Steps: 1), input.Key, "verify");
            }
            for (var i = 0; i < input.MapChildren; i++)
            {
                Add(new($"{input.Key}/map/{i}", Steps: 1), input.Key, "verify");
            }
        }
    }

    /// <summary>A root's own expected outcome, without the descendants <see cref="Expected"/> would add.</summary>
    public static ExpectedOutcome Root(WorkInput input) => Outcome(input, null, "verify");

    /// <summary>
    /// What a root's tree holds once it ends: its descendants and those that succeed, the steps it commits, and the rows
    /// its handler's writes leave. They follow from the input's shape alone, so each shape is modelled once.
    /// </summary>
    public static TreeTotals Totals(WorkInput input) => Shapes.GetOrAdd(input with { Key = "shape", Payload = null }, static shape =>
        {
            var tree = Expected([shape]);
            // A poisoned handler throws before it writes; a reset clears the checkpoints, but not notes or alerts.
            var written = !shape.Poison;
            var kept = written && shape.Control != "reset";
            return new(
                tree.Length - 1,
                tree.Count(e => e.Parent is not null && e.Status == "Succeeded"),
                tree.Sum(e => e.Steps!.Count),
                kept ? shape.Variables : 0,
                kept && shape.Progress > 0 ? 1 : 0,
                written ? shape.Notes : 0,
                written && shape.Alert ? 1 : 0,
                0,
                0
            );
        });

    // This model intentionally does not call the handler or an Acta transition helper.
    private static ExpectedOutcome Outcome(WorkInput input, string? parent, string jobNamespace)
    {
        var status =
            input.Poison || input.Control == "fail" ? "Failed"
            : input.Control == "cancel" ? "Cancelled"
            : "Succeeded";
        // No one raises the signal, so a wait with a timeout runs out and the handler returns before anything else.
        var expires = input.Signal is not null && input.SignalTimeoutSeconds > 0;
        string? result;
        if (status != "Succeeded")
        {
            result = null;
        }
        else if (expires)
        {
            result = "expired";
        }
        else if (
            input.Steps > 0
            || input.Children > 0
            || input.Variables > 0
            || input.CallChildren > 0
            || input.MapChildren > 0
            || input.Lock
            || input.Alert
        )
        {
            result = (
                7L * input.Steps * (input.Steps + 1) / 2
                + input.Children
                - (input.PartialFailure ? 1 : 0)
                + (input.Variables > 0 ? 5 + 11L * input.Variables * (input.Variables + 1) / 2 + 1 : 0)
                + 7L * (input.CallChildren + input.MapChildren)
                + (input.Lock ? 13 : 0)
                + (input.Alert ? 1 : 0)
            ).ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            var data = Encoding.UTF8.GetBytes(input.Payload ?? input.Key);
            for (var round = 0; round < input.CpuRounds; round++)
            {
                data = SHA256.HashData(data);
            }
            result = Convert.ToHexStringLower(SHA256.HashData(data));
        }
        return new(
            input.Key,
            status,
            result,
            parent,
            expires || input.Control == "reset"
                ? []
                : Enumerable
                    .Range(1, input.Steps)
                    .Select(i => $"step-{i}={i * 7L}")
                    .Concat(input.EffectMode is null ? [] : EffectStep)
                    .Concat(input.Alert ? AlertSteps : [])
                    .ToArray(),
            jobNamespace
        );
    }

    /// <summary>A seeded payload; the same seed always gives the same text.</summary>
    internal static string Payload(int length, int seed) => string.Create(length, seed, static (span, s) =>
        {
            var random = new Random(s);
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Alphabet[random.Next(Alphabet.Length)];
            }
        });
}

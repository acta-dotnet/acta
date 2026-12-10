using Acta;

namespace TestJobs;

/// <summary>
/// Handlers exercising <c>MaxInlinePayloadBytes</c> inside a running handler: an oversize write of a variable, progress,
/// or a note's detail must throw <c>PayloadTooLargeException</c>, since the handler sends it, while a result past the cap is
/// stored, since its body has already run.
/// </summary>
public static class PayloadProbes
{
    // Comfortably larger than the small cap the spec configures.
    private static string BigValue() => new('x', 8 * 1024);

    /// <summary>A text of <paramref name="length"/> letters in a repeating run, so a read that lost or reordered bytes differs.</summary>
    public static string Text(int length) => string.Create(length, 0, static (chars, _) =>
        {
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = (char)('a' + (i % 26));
            }
        });

    /// <summary>
    /// Makes the write its input names with a value past the cap and returns the entry point the refusal names, or
    /// "stored" when nothing refused it.
    /// </summary>
    [Job("oversize-write-probe")]
    public static async Task<string> MakeOversizeWrite(OversizeWriteInput input, JobContext ctx, CancellationToken ct)
    {
        try
        {
            await (
                input.Write switch
                {
                    "variable" => ctx.SetVariableAsync("big", BigValue()),
                    "variable-payload" => ctx.SetVariableAsync("big", JobPayload.Json(BigValue())),
                    "variable-factory" => ctx.GetOrSetVariableAsync("big", BigValue),
                    "progress" => ctx.SetProgressAsync(BigValue()),
                    "note" => ctx.NoteAsync("A note whose detail is past the cap.", BigValue()),
                    _ => throw new ArgumentOutOfRangeException(nameof(input), input.Write, "Not a write this probe makes."),
                }
            );
            return "stored";
        }
        catch (PayloadTooLargeException refused)
        {
            return refused.EntryPoint;
        }
    }

    /// <summary>Returns <see cref="Text"/> of the length its input names, which a spec sets past the cap.</summary>
    [Job("oversize-result-probe")]
    public static Task<string> ReturnOversizeResult(OversizeResultInput input, JobContext ctx, CancellationToken ct) =>
        Task.FromResult(Text(input.Length));

    /// <summary>
    /// Returns "old" from its first execution and throws a never-retried exception from any later one: a restarted job
    /// fails for good, and no read answers the first execution's "old" for it.
    /// </summary>
    [Job("old-then-failing-probe")]
    public static Task<string> ReturnOldThenFail(OldThenFailingInput input, JobContext ctx, CancellationToken ct) =>
        ctx.ExecutionNumber == 1 ? Task.FromResult("old") : throw new NotSupportedException("The second execution fails.");
}

public sealed record OversizeResultInput(int Length);

public sealed record OversizeWriteInput(string Write);

public sealed record OldThenFailingInput(int Ignored);

using Acta;

namespace TestJobs;

public sealed record StoredNote(string Message);

public sealed record StoredDefault(string Message)
{
    public StoredDefault()
        : this(StoredJsonProbe.Text) { }
}

/// <summary>
/// Stores its input wherever a handler stores a value: a variable, a step's result, a note's detail, and, as the value
/// of the signal it waits for, its own result.
/// </summary>
public static class StoredJsonProbe
{
    /// <summary>Letters outside ASCII, the characters a web page's encoder escapes, a quote and a backslash.</summary>
    public const string Text = "Vončina's <b> 1+1 & 日本 \"q\" \\";

    [Job("stored-json-probe")]
    public static async Task<StoredNote> Run(StoredNote input, JobContext ctx, CancellationToken ct)
    {
        await ctx.SetVariableAsync("note", input);
        await ctx.RunStepAsync("copy", _ => Task.FromResult(input));
        var raised = await ctx.WaitSignalAsync<StoredNote>("review");
        await ctx.NoteAsync("read", input);
        return raised!;
    }

    /// <summary>A scheduled job, whose definition stores the default input each firing starts from.</summary>
    [Job("stored-json-scheduled")]
    [Schedule("daily", "0 0 * * *")]
    public static Task Scheduled(StoredDefault input, CancellationToken ct) => Task.CompletedTask;
}

using Acta;

namespace TripleDouble;

public sealed record StatLine(string GameId, int PlayerNumber, int Points, int Rebounds, int Assists);

public sealed class TripleDoubleParty(HighlightStudio video, FanPushGateway push, RecordBook records, WorkerRun run)
{
    [Job("triple-double")]
    public async Task Celebrate(StatLine line, JobContext ctx, CancellationToken ct)
    {
        // A step runs its code and saves the result in your database before the next line runs.
        var clip = await ctx.RunStepAsync("cut-highlight", step => video.CutAsync(line.GameId, line.PlayerNumber, ct));

        // After a crash this step can run a second time. Its key is the same both times,
        // so the push gateway can tell it is a repeat and sends only once.
        await ctx.RunStepAsync("push-fans", step =>
            push.SendAsync($"#{line.PlayerNumber} did it again", clip.Url, step.IdempotencyKey, ct)
        );

        // The demo kills the process on this line. Another worker then runs this method again from the top.
        // The two steps above are already saved, so they do not run again: no second clip, no second push.
        // Only the step below is left to do.
        run.KillWorkerHere();

        await ctx.RunStepAsync("update-record-book", step => records.AddAsync(line, step.IdempotencyKey, ct));
    }
}

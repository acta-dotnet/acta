using System.Diagnostics;
using Acta;
using Acta.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TripleDouble;

[assembly: JobNamespace("triple-double")]

// One program plays every part. Started with the word "worker", it is one worker of one game.
if (args is ["worker", var number, var game, var killAt])
{
    var run = new WorkerRun(number, game, killAt);
    Directory.CreateDirectory(run.Folder);
    await using var acta = await ActaHost.OpenSqliteAsync(
        run.Database,
        j => j.AddWorker<TripleDoubleJobs>(),
        services =>
        {
            services.AddSingleton(run);
            services.AddSingleton<HighlightStudio>();
            services.AddSingleton<FanPushGateway>();
            services.AddSingleton<RecordBook>();
        }
    );

    // The game's id is in the idempotency key, so worker 2's enqueue finds the job that worker 1 made.
    var line = new StatLine(game, PlayerNumber: 77, Points: 34, Rebounds: 12, Assists: 11);
    await acta.Jobs.EnqueueAsync(line, o => o.IdempotencyKey($"triple-double:{game}"));

    // Worker 1 never gets past this line: its kill point ends the process.
    var party = await acta.Jobs.WaitAsync(JobLookup.ByIdempotencyKey("triple-double", $"triple-double:{game}"), TimeSpan.FromMinutes(1));
    Console.WriteLine($"job: {party.Status}; pushes sent: {acta.Services.GetRequiredService<FanPushGateway>().Sends()}");
    Console.WriteLine($"database: {run.Database}");
    return;
}

await PlayAsync("Game 1: the worker dies after the push is recorded", "after-push");
await PlayAsync("Game 2: the worker dies after the push went out, before it is recorded", "mid-push");
Console.WriteLine("The worker didn't make it. The party did.");

// A game is two workers, one after the other, on the same database. Nothing here stops worker 1: its kill point does.
static async Task PlayAsync(string title, string killAt)
{
    Console.WriteLine(title);
    var game = $"game-{Guid.NewGuid().ToString("N")[..8]}";
    await RunWorkerAsync(1, game, killAt);
    Console.WriteLine("[worker 1] gone. Starting worker 2 on the same database...");
    await RunWorkerAsync(2, game, "never");
}

// A worker is a copy of this program, started with the word "worker" and the point where it dies.
static async Task RunWorkerAsync(int number, string game, string killAt)
{
    using var worker = Process.Start(Environment.ProcessPath!, $"worker {number} {game} {killAt}");
    await worker.WaitForExitAsync();
}

namespace TripleDouble
{
    /// <summary>
    /// Which worker of a game this process is, where it dies, and the folder both workers share. The folder sits under the
    /// one you run from, so its path reads the same on Windows, macOS and Linux.
    /// </summary>
    public sealed record WorkerRun(string Number, string Game, string KillAt)
    {
        public string Folder => $"acta-tutorial/{Game}";

        public string Database => $"{Folder}/party.db";

        public void Say(string text) => Console.WriteLine($"[worker {Number}] {text}");

        /// <summary>Game 1. The handler calls this after push-fans is recorded.</summary>
        public void KillWorkerHere() => Kill("after-push", "cut-highlight and push-fans are recorded");

        /// <summary>Game 2. The push gateway calls this after the push went out, before its step is recorded.</summary>
        public void KillWorkerMidPush() => Kill("mid-push", "the push went out and its step is not recorded yet");

        private void Kill(string point, string state)
        {
            if (KillAt == point)
            {
                Say($"{state}; pulling the power cord now...");
                Process.GetCurrentProcess().Kill();
            }
        }
    }

    public sealed record HighlightClip(string Url);

    /// <summary>Stands in for the video service.</summary>
    public sealed class HighlightStudio(WorkerRun run)
    {
        public Task<HighlightClip> CutAsync(string gameId, int playerNumber, CancellationToken ct)
        {
            var url = $"https://clips.example/{gameId}/no-{playerNumber}.mp4";
            run.Say($"cut-highlight -> rendered {url}");
            return Task.FromResult(new HighlightClip(url));
        }
    }

    /// <summary>
    /// Stands in for the push provider. Like a real one, it sends once for each idempotency key. It keeps the keys in a
    /// file, so what it remembers outlives a killed worker.
    /// </summary>
    public sealed class FanPushGateway(WorkerRun run)
    {
        private readonly string _sent = $"{run.Folder}/push.log";

        // learn: The gateway sends once for each key
        public Task SendAsync(string message, string clipUrl, string idempotencyKey, CancellationToken ct)
        {
            if (File.Exists(_sent) && File.ReadLines(_sent).Contains(idempotencyKey))
            {
                run.Say("push-fans -> the gateway has seen this key and sends nothing");
                return Task.CompletedTask;
            }

            File.AppendAllLines(_sent, [idempotencyKey]);
            run.Say($"push-fans -> buzzed a million phones: \"{message}\" ({clipUrl})");
            run.KillWorkerMidPush();
            return Task.CompletedTask;
        }

        // learn: end

        public int Sends() => File.ReadLines(_sent).Count();
    }

    /// <summary>
    /// Stands in for your own table. A real one takes the idempotency key as a unique column, so the same entry written
    /// twice is one row.
    /// </summary>
    public sealed class RecordBook(WorkerRun run)
    {
        public Task AddAsync(StatLine line, string idempotencyKey, CancellationToken ct)
        {
            run.Say($"update-record-book -> logged #{line.PlayerNumber}: {line.Points}p / {line.Rebounds}r / {line.Assists}a");
            return Task.CompletedTask;
        }
    }
}

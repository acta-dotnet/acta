using System.Diagnostics;
using System.Text.Json;
using Acta;

namespace UpgradeProof;

public sealed record Quote(Guid Id, decimal Total);

public sealed record Parcel(Guid Id);

public sealed record LedgerEntry(int Number);

/// <summary>Both builds declare the same jobs.</summary>
public static class ShopJobs
{
    [Job("charge-order")]
    public static Task ChargeAsync(JobContext ctx) =>
        ctx.RunStepAsync("charge-card", step => Effects.WriteAndHoldAsync(ctx, "charge-card", step.IdempotencyKey));

    [Job("quote-order")]
    public static async Task<Quote> QuoteAsync(JobContext ctx)
    {
        var quote = await ctx.RunStepAsync("price-order", () =>
        {
            // A new id at every run, so a value read back cannot be one computed again.
            var priced = new Quote(Guid.NewGuid(), 129.90m);
            Effects.Write(ctx, "price-order", priced.Id);
            return Task.FromResult(priced);
        });
        await ctx.WaitSignalAsync("approval");
        return quote;
    }

    [Job("pay-supplier")]
    public static Task PayAsync(JobContext ctx) =>
        ctx.RunStepAsync("send-wire", step => Effects.WriteAndHoldAsync(ctx, "send-wire", step.IdempotencyKey), atMostOnce: true);

    [Job("fulfil-order")]
    public static async Task<Parcel> FulfilAsync(JobContext ctx)
    {
        await ctx.RunStepAsync("reserve-stock", () => Effects.WriteAsync(ctx, "reserve-stock"));
        var parcel = await ctx.CallChildAsync("parcel", UpgradeJobs.PackParcel());
        parcel.ThrowIfFailed();
        return parcel.Value!;
    }

    [Job("pack-parcel")]
    public static Task<Parcel> PackAsync(JobContext ctx) => ctx.RunStepAsync("pack", async () =>
        {
            var parcel = new Parcel(Guid.NewGuid());
            await Effects.WriteAndHoldAsync(ctx, "pack", parcel.Id);
            return parcel;
        });

    [Job("remind-customer")]
    public static async Task RemindAsync(JobContext ctx)
    {
        await ctx.RunStepAsync("thank-customer", () => Effects.WriteAsync(ctx, "thank-customer"));
        // Long enough for the previous release to end and the current build to start.
        await ctx.SleepAsync("a-while", TimeSpan.FromSeconds(10));
        await ctx.RunStepAsync("ask-review", () => Effects.WriteAsync(ctx, "ask-review"));
    }

    [Job("import-prices")]
    public static async Task<int> ImportAsync(JobContext ctx)
    {
        await ctx.GetOrSetVariableAsync("cursor", () =>
        {
            var cursor = Random.Shared.Next(1000, int.MaxValue);
            Effects.Write(ctx, "first-cursor", cursor);
            return cursor;
        });
        await ctx.WaitSignalAsync("go");
        return await ctx.GetVariableAsync<int>("cursor");
    }

    [Job("post-entry", Lane = "books")]
    public static Task PostAsync(LedgerEntry entry, JobContext ctx) =>
        ctx.RunStepAsync("post", () => Effects.WriteAndHoldAsync(ctx, "post", entry.Number));

    [Job("stamp-invoice")]
    public static Task StampAsync(JobContext ctx) => Effects.WriteAsync(ctx, "stamp");

    /// <summary>States no misfire strategy, so its definition holds the default of the release that deployed it.</summary>
    [Job("close-books")]
    [Schedule("yearly", "0 0 1 1 *")]
    public static void CloseBooks() { }
}

/// <summary>One run of a body: the job, what the body recorded, and the Acta version it ran on.</summary>
public sealed record BodyRun(Guid Job, DateTime AtUtc, string Version, string Value);

/// <summary>
/// What the bodies did outside the ledger, and the marks the legs leave each other. Every run writes a file of its own,
/// so two processes never write one file.
/// </summary>
public static class Effects
{
    private const string Gate = "gate-open";
    private static int s_written;

    public static string Folder { get; set; } = "";

    /// <summary>The bodies that hold go on only while the gate is open.</summary>
    public static void OpenGate() => Mark(Gate);

    public static void CloseGate() => File.Delete(PathOf(Gate));

    public static void Mark(string name, string text = "") => File.WriteAllText(PathOf(name), text);

    public static bool Marked(string name) => File.Exists(PathOf(name));

    public static string ReadMark(string name) => File.ReadAllText(PathOf(name));

    public static async Task WriteAndHoldAsync(JobContext ctx, string body, object value)
    {
        Write(ctx, body, value);
        await Until.HoldsAsync($"the gate, in '{body}'", () => Task.FromResult(Marked(Gate)));
    }

    public static Task WriteAsync(JobContext ctx, string body, object? value = null)
    {
        Write(ctx, body, value);
        return Task.CompletedTask;
    }

    public static void Write(JobContext ctx, string body, object? value = null)
    {
        var path = PathOf($"{body}.{Environment.ProcessId}-{Interlocked.Increment(ref s_written)}");
        var run = new BodyRun(ctx.JobRef.Value, DateTime.UtcNow, EngineVersion, $"{value}");
        File.WriteAllText(path + ".part", JsonSerializer.Serialize(run));
        // Read only whole: a reader looks for the last extension.
        File.Move(path + ".part", path + ".run");
    }

    /// <summary>The runs of a body, oldest first: of every job, or of one.</summary>
    public static BodyRun[] Read(string body, JobRef? job = null) =>
        [
            .. Directory
                .EnumerateFiles(Folder, $"{body}.*.run")
                .Select(path => JsonSerializer.Deserialize<BodyRun>(File.ReadAllText(path))!)
                .Where(run => job is null || run.Job == job.Value.Value)
                .OrderBy(run => run.AtUtc),
        ];

    public static string EngineVersion { get; } = Database.VersionOf(typeof(IJobs).Assembly);

    private static string PathOf(string name) => Path.Combine(Folder, name);
}

public static class Until
{
    /// <summary>The longest any wait of the proof takes; a passing run leaves each one at once.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    public static async Task HoldsAsync(string what, Func<Task<bool>> holds)
    {
        var since = Stopwatch.GetTimestamp();
        while (!await holds())
        {
            if (Stopwatch.GetElapsedTime(since) > Limit)
            {
                throw new TimeoutException($"Waited {Limit} for {what}.");
            }
            await Task.Delay(20);
        }
    }
}

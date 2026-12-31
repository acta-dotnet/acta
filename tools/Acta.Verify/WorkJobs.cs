using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Acta;
using Microsoft.Data.Sqlite;

[assembly: JobNamespace("verify")]

namespace Acta.Verify;

public sealed record WorkInput(
    string Key,
    int Steps = 0,
    int Children = 0,
    int Depth = 0,
    int WorkMs = 0,
    int Failures = 0,
    bool Poison = false,
    string? Signal = null,
    int SleepSeconds = 0,
    string? Payload = null,
    int CpuRounds = 0,
    string ChildNamespace = "verify",
    int ChildWindow = 100,
    bool PartialFailure = false,
    string? Boundary = null,
    string? EffectMode = null,
    bool AtMostOnce = false,
    bool Witness = false,
    int SignalTimeoutSeconds = 0,
    string? AfterChildrenSignal = null,
    int Variables = 0,
    int Notes = 0,
    int Progress = 0,
    int CallChildren = 0,
    int MapChildren = 0,
    bool Lock = false,
    bool Alert = false,
    int RescheduleSeconds = 0,
    string? Control = null
);

public sealed class WorkHandler(EffectClient effects, SqlProviderOptions store)
{
    [Job("resilient-work", MaxAttempts = 100, Backoff = "1s..1s")]
    public Task<string> RunResilient(WorkInput input, JobContext ctx, CancellationToken ct) => Run(input, ctx, ct);

    [Job("retained-work", MaxAttempts = 4, Backoff = "1s..1s")]
    public Task<string> RunRetained(WorkInput input, JobContext ctx, CancellationToken ct) => Run(input, ctx, ct);

    [Job("work", MaxAttempts = 4, Backoff = "1s..1s", EventRecording = EventRecording.Audit)]
    public async Task<string> Run(WorkInput input, JobContext ctx, CancellationToken ct)
    {
        if (input.Witness)
        {
            await ctx.NoteAsync("begin " + input.Key);
        }
        if (input.Boundary == "hold" && ctx.ExecutionNumber == 1)
        {
            // Held until its worker is killed, the lease keeps renewing meanwhile; the reclaimed attempt runs on.
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }
        if (input.Boundary == "claim" && ctx.ExecutionNumber == 1)
        {
            // The held body ignores its attempt token, so an attempt whose lease lapsed at the barrier still returns a
            // result for the engine to complete, and the receipt records that it got that far.
            await effects.CallAsync("barrier", input.Key, "claim", false, 0, CancellationToken.None);
            await effects.CallAsync("receipt", input.Key, "claim-returned", false, 0, CancellationToken.None);
        }
        if (input.Poison || ctx.ExecutionNumber <= input.Failures)
        {
            throw new InvalidOperationException("Declared deterministic workload failure.");
        }
        // Each holds the job once: the next execution, after the trial's resume or the rescheduled instant, runs on.
        if (ctx.ExecutionNumber == 1 && input.Control == "pause")
        {
            await ctx.PauseAsync("Verify pauses the job once; the trial resumes it.");
        }
        if (ctx.ExecutionNumber == 1 && input.RescheduleSeconds > 0)
        {
            await ctx.RescheduleAsync(TimeSpan.FromSeconds(input.RescheduleSeconds));
        }
        if (input.SleepSeconds > 0)
        {
            await ctx.SleepAsync("sleep", TimeSpan.FromSeconds(input.SleepSeconds));
        }
        if (input.Signal is not null)
        {
            if (input.SignalTimeoutSeconds > 0)
            {
                var signalled = await ctx.WaitSignalAsync(input.Signal, TimeSpan.FromSeconds(input.SignalTimeoutSeconds));
                return signalled.TimedOut ? "expired" : "signalled";
            }
            await ctx.WaitSignalAsync(input.Signal);
        }
        if (input.WorkMs > 0 && input.EffectMode is null)
        {
            await Task.Delay(input.WorkMs, ct);
        }
        long sum = 0;
        if (input.EffectMode == "database")
        {
            // The effect is a row in the ledger's own database, written on the step's transaction. A worker killed at
            // the barrier leaves it uncommitted, so however often the body runs, the table holds the row once.
            await ctx.RunStepAsync("effect", async step =>
            {
                var connection = await step.GetDbConnectionAsync();
                await using var insert = connection.CreateCommand();
                insert.Transaction = await step.GetDbTransactionAsync();
                insert.CommandText =
                    $"INSERT INTO {DomainEffects.Table(connection is SqliteConnection, store.Schema)}(business_key) VALUES(@key)";
                var key = insert.CreateParameter();
                key.ParameterName = "@key";
                key.Value = input.Key;
                insert.Parameters.Add(key);
                await insert.ExecuteNonQueryAsync(ct);
                if (input.Boundary == "effect" && ctx.ExecutionNumber == 1)
                {
                    await effects.CallAsync("barrier", input.Key, "effect", false, 0, ct);
                }
            });
            if (input.Boundary == "completion" && ctx.ExecutionNumber == 1)
            {
                await effects.CallAsync("barrier", input.Key, "completion", false, 0, ct);
            }
        }
        else if (input.EffectMode is not null)
        {
            await ctx.RunStepAsync(
                "effect",
                async () =>
                {
                    await effects.CallAsync("effect", input.Key, null, input.EffectMode == "idempotent", input.WorkMs, ct);
                    if (input.Boundary == "effect" && ctx.ExecutionNumber == 1)
                    {
                        await effects.CallAsync("barrier", input.Key, "effect", false, 0, ct);
                    }
                },
                atMostOnce: input.AtMostOnce
            );
            if (input.Boundary == "completion" && ctx.ExecutionNumber == 1)
            {
                await effects.CallAsync("barrier", input.Key, "completion", false, 0, ct);
            }
        }
        for (var i = 1; i <= input.Steps; i++)
        {
            var number = i;
            sum += await ctx.RunStepAsync($"step-{i}", async step =>
            {
                if (input.Boundary == "checkpoint")
                {
                    await ctx.NoteAsync($"checkpoint-body {number}");
                }
                return number * 7L;
            });
            if (i == 2 && input.Boundary == "checkpoint" && ctx.ExecutionNumber == 1)
            {
                await effects.CallAsync("barrier", input.Key, "checkpoint", false, 0, ct);
            }
        }
        if (input.Children > 0)
        {
            for (var first = 0; first < input.Children; first += input.ChildWindow)
            {
                List<EnqueueJobResponse> children = [];
                for (var i = first; i < Math.Min(first + input.ChildWindow, input.Children); i++)
                {
                    var child = new WorkInput(
                        $"{input.Key}/child-{i}",
                        Children: input.Depth > 1 ? 3 : 0,
                        Depth: Math.Max(0, input.Depth - 1),
                        Poison: input.PartialFailure && i == 0,
                        ChildNamespace: input.ChildNamespace,
                        // Only the parent's cancellation ends these in time.
                        SleepSeconds: input.Boundary == "cancel" ? 3600 : 0,
                        Boundary: input.Boundary == "join-after" && i == input.Children - 1 ? "claim" : null
                    );
                    var handle = await ctx.EnqueueChildAsync(
                        $"child-{i}",
                        input.ChildNamespace,
                        "work",
                        JobPayload.Json(child, WorkJson.Default.WorkInput)
                    );
                    children.Add(handle);
                    if (i == 3 && input.Boundary is "children" or "cancel" && ctx.ExecutionNumber == 1)
                    {
                        await effects.CallAsync("barrier", input.Key, input.Boundary, false, 0, ct);
                    }
                }
                if (input.Boundary == "join-before" && ctx.ExecutionNumber == 1)
                {
                    await effects.CallAsync("barrier", input.Key, "join-before", false, 0, ct);
                }
                var joined = await ctx.WaitChildrenAsync(children);
                foreach (var outcome in joined.Children)
                {
                    if (outcome.Succeeded)
                    {
                        sum++;
                    }
                }
            }
        }
        for (var c = 0; c < input.CallChildren; c++)
        {
            var called = await ctx.CallChildAsync($"call-{c}", VerifyJobs.Work(new WorkInput($"{input.Key}/call-{c}", Steps: 1)));
            sum += long.Parse(called.ValueOrThrow(), CultureInfo.InvariantCulture);
        }
        if (input.MapChildren > 0)
        {
            var mapped = await ctx.MapAsync(
                "map",
                Enumerable.Range(0, input.MapChildren),
                i => i,
                i => VerifyJobs.Work(new WorkInput($"{input.Key}/map/{i}", Steps: 1))
            );
            foreach (var item in mapped.Items)
            {
                sum += long.Parse(item.Outcome.ValueOrThrow(), CultureInfo.InvariantCulture);
            }
        }
        if (input.Variables > 0)
        {
            for (var v = 1; v <= input.Variables; v++)
            {
                await ctx.SetVariableAsync($"var-{v}", v * 11L);
            }
            // Every read goes to the database, so the sum shows what landed: an absent var-0 is stored, the rest read
            // back, and the last deleted.
            sum += await ctx.GetOrSetVariableAsync("var-0", () => 5L);
            for (var v = 1; v <= input.Variables; v++)
            {
                sum += await ctx.GetVariableAsync<long>($"var-{v}");
            }
            sum += await ctx.DeleteVariableAsync($"var-{input.Variables}") ? 1 : 0;
        }
        for (var n = 1; n <= input.Notes; n++)
        {
            await ctx.NoteAsync($"note-{n}");
        }
        for (var p = 1; p <= input.Progress; p++)
        {
            await ctx.SetProgressAsync((long)p);
        }
        if (input.Lock)
        {
            sum += await ctx.RunWithLockAsync($"lock-{input.Key}", () => Task.FromResult(13L));
        }
        if (input.Alert)
        {
            await ctx.RunStepAsync("alert-raise", async step =>
            {
                await ctx.AlertAsync("Verify alert", input.Key, deduplicationKey: input.Key);
            });
            sum += await ctx.RunStepAsync("alert-resolve", async step => await ctx.ResolveAlertAsync(input.Key) ? 1L : 0L);
        }
        var bytes = Encoding.UTF8.GetBytes(input.Payload ?? input.Key);
        if (input.AfterChildrenSignal is not null)
        {
            await ctx.WaitSignalAsync(input.AfterChildrenSignal);
        }
        for (var i = 0; i < input.CpuRounds; i++)
        {
            bytes = SHA256.HashData(bytes);
        }
        if (input.Witness)
        {
            await ctx.NoteAsync("end " + input.Key);
        }
        switch (input.Control)
        {
            case "fail":
                await ctx.FailAsync("Verify ends the job Failed by design.");
                break;
            case "cancel":
                await ctx.CancelAsync("Verify ends the job Cancelled by design.");
                break;
            case "reset":
                await ctx.ResetStateAsync();
                break;
        }
        return
            input.Steps > 0
            || input.Children > 0
            || input.Variables > 0
            || input.CallChildren > 0
            || input.MapChildren > 0
            || input.Lock
            || input.Alert
            ? sum.ToString(CultureInfo.InvariantCulture)
            : Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

public sealed class LateWorkHandler(EffectClient effects)
{
    [Job("late-work", MaxAttempts = 1, ExecutionTimeout = "1s")]
    public async Task<string> Run(WorkInput input, JobContext ctx, CancellationToken ct)
    {
        await effects.CallAsync("effect", input.Key, null, false, 2500, CancellationToken.None);
        await ctx.SetVariableAsync("late-write", true);
        return "late";
    }
}

[JsonSourceGenerationOptions]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(FixtureValueV1))]
[JsonSerializable(typeof(FixtureValueV2))]
[JsonSerializable(typeof(IncompatibleFixtureInput))]
[JsonSerializable(typeof(ListEventsItem[]))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ParityInput))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(WorkInput))]
public partial class WorkJson : JsonSerializerContext;

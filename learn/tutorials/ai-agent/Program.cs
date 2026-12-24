using System.Diagnostics;
using Acta;
using Acta.Sqlite;
using AiAgent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

[assembly: JobNamespace("support")]

// One program plays every part. Started with the word "worker", it is one worker on the ticket's database.
if (args is ["worker", var number, var workerTicket, var killAt])
{
    var run = new WorkerRun(number, workerTicket, killAt);
    Directory.CreateDirectory(run.Folder);
    await using var worker = await ActaHost.OpenSqliteAsync(
        run.Database,
        j => j.AddWorker<SupportJobs>(),
        services =>
            services
                .AddSingleton(run)
                .AddSingleton<IChatClient, ScriptedModel>()
                .AddSingleton<PaymentProvider>()
                .AddSingleton<SupportTools>()
    );

    // The ticket's id is in the idempotency key, so a ticket that arrives again finds the job it already has.
    var text = "My espresso machine, order 1042, never arrived. I want my money back.";
    await worker.Jobs.EnqueueAsync(new Ticket(workerTicket, text), o => o.IdempotencyKey($"support-ticket:{workerTicket}"));

    // A worker runs until the ticket is answered, or until it is killed.
    _ = await worker.Jobs.WaitAsync(JobLookup.ByIdempotencyKey("support", $"support-ticket:{workerTicket}"), TimeSpan.FromMinutes(1));
    return;
}

// Started plainly, it is the desk: it starts the workers, kills one of them, and plays the person who approves.
var ticket = $"ticket-{Guid.NewGuid().ToString("N")[..8]}";
var job = JobLookup.ByIdempotencyKey("support", $"support-ticket:{ticket}");
var desk = new WorkerRun("desk", ticket, "never");

Console.WriteLine("Kill 1: the worker dies after the first model response is recorded");
await RunWorkerAsync(1, "before-first-tool");
Console.WriteLine("[worker 1] gone. Starting worker 2 on the same database...");
using var second = StartWorker(2, "never");

// The desk opens the same database and runs no worker. It looks until the job waits for a person, for a minute at most.
await using var acta = await ActaHost.OpenSqliteAsync(desk.Database);
using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(1));
ExplainJobResponse? waiting;
do
{
    await Task.Delay(100, patience.Token);
    waiting = await acta.Jobs.ExplainAsync(job, patience.Token);
} while (waiting?.ActiveWait is null);

Console.WriteLine("Kill 2: the worker dies while the job waits for a person");
Console.WriteLine($"[desk] {waiting.Headline}");
second.Kill();
await second.WaitForExitAsync();
Console.WriteLine("[desk] worker 2 is killed. No worker is running, and the job still waits.");
var signal = waiting.ActiveWait.Name;
var raised = await acta.Jobs.RaiseSignalAsync(job, signal);
Console.WriteLine($"[desk] a person approves: signal {signal} is {raised.Action}, and the job is {raised.Status}");

Console.WriteLine("Kill 3: the worker dies after the refund went out, before its step is recorded");
await RunWorkerAsync(3, "after-refund");
Console.WriteLine("[worker 3] gone. Starting worker 4 on the same database...");
await RunWorkerAsync(4, "never");

var outcome = await acta.Jobs.WaitAsync<string>(job, TimeSpan.FromSeconds(5));
Console.WriteLine($"reply: {outcome.ValueOrThrow()}");
Console.WriteLine($"model calls paid for: {new ScriptedModel(desk).Calls()}; refunds: {new PaymentProvider(desk).Refunds()}");
Console.WriteLine($"database: {desk.Database}");

// A worker is a copy of this program, started with the word "worker" and the point where it dies.
Process StartWorker(int number, string killAt) => Process.Start(Environment.ProcessPath!, $"worker {number} {ticket} {killAt}");

async Task RunWorkerAsync(int number, string killAt)
{
    using var worker = StartWorker(number, killAt);
    await worker.WaitForExitAsync();
}

namespace AiAgent
{
    /// <summary>
    /// Which worker this process is, where it dies, and the folder every worker of the ticket shares. The folder sits
    /// under the one you run from, so its path reads the same on Windows, macOS and Linux.
    /// </summary>
    public sealed record WorkerRun(string Number, string Ticket, string KillAt)
    {
        public string Folder => $"acta-tutorial/{Ticket}";

        public string Database => $"{Folder}/support.db";

        public void Say(string text) => Console.WriteLine($"[worker {Number}] {text}");

        /// <summary>Kill 1. The tools call this before the first tool runs, when model-1 is already recorded.</summary>
        public void KillWorkerBeforeFirstTool() => Kill("before-first-tool", "model-1 is recorded and no tool has run yet");

        /// <summary>Kill 3. The payment provider calls this after the refund went out, before its step is recorded.</summary>
        public void KillWorkerAfterRefund() => Kill("after-refund", "the refund went out and its step is not recorded yet");

        private void Kill(string point, string state)
        {
            if (KillAt == point)
            {
                Say($"{state}; pulling the power cord now...");
                Process.GetCurrentProcess().Kill();
            }
        }
    }

    /// <summary>
    /// Stands in for a model provider: the same four answers on every run, so the tutorial needs no API key. It counts
    /// its calls in a file, so the count outlives a killed worker.
    /// </summary>
    public sealed class ScriptedModel(WorkerRun run) : IChatClient
    {
        private readonly string _calls = $"{run.Folder}/model.log";

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            var answered = messages.Count(m => m.Role == ChatRole.Tool);
            File.AppendAllLines(_calls, [$"call {answered + 1}"]);
            var (says, reply) = answered switch
            {
                0 => Ask("call_A1", "look_up_order", new() { ["orderId"] = "1042" }),
                1 => Ask("call_B2", "ask_carrier", new() { ["tracking"] = "ZX-77" }),
                2 => Ask("call_C3", "refund", new() { ["orderId"] = "1042", ["amount"] = "189.00" }),
                _ => (
                    "writes the reply",
                    new(
                        ChatRole.Assistant,
                        // What the customer reads.
                        "Your espresso machine was lost in transit. We have refunded 189.00 EUR to your card."
                    )
                ),
            };

            run.Say($"model call {answered + 1} -> {says}");
            return Task.FromResult(new ChatResponse(reply));
        }

        private static (string Says, ChatMessage Reply) Ask(string callId, string tool, Dictionary<string, object?> args) =>
            ($"asks for {tool}", new(ChatRole.Assistant, [new FunctionCallContent(callId, tool, args)]));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        public int Calls() => File.Exists(_calls) ? File.ReadLines(_calls).Count() : 0;
    }

    /// <summary>
    /// Stands in for a payment provider. Like a real one, it keeps what it did under each idempotency key. It keeps that
    /// in a file, so what it remembers outlives a killed worker.
    /// </summary>
    public sealed class PaymentProvider(WorkerRun run)
    {
        private readonly string _refunds = $"{run.Folder}/refunds.log";

        // learn: The provider refunds once for each key
        public Task<string> RefundAsync(string orderId, string amount, string idempotencyKey, CancellationToken ct)
        {
            var earlier = File.Exists(_refunds)
                ? File.ReadLines(_refunds).FirstOrDefault(l => l.StartsWith(idempotencyKey + "|", StringComparison.Ordinal))
                : null;
            if (earlier is not null)
            {
                run.Say("refund -> the provider has seen this key and moves no money");
                return Task.FromResult(earlier.Split('|')[1]);
            }

            var receipt = $"Refunded {amount} EUR for order {orderId}.";
            File.AppendAllLines(_refunds, [$"{idempotencyKey}|{receipt}"]);
            run.Say($"refund -> {amount} EUR goes back to the card for order {orderId}");
            run.KillWorkerAfterRefund();
            return Task.FromResult(receipt);
        }

        // learn: end

        public int Refunds() => File.Exists(_refunds) ? File.ReadLines(_refunds).Count() : 0;
    }
}

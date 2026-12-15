# Build an AI agent that survives crashes without refunding twice

Durable AI execution with .NET, Microsoft.Extensions.AI and Acta. No message broker. No orchestration server. No dedicated agent framework.

About 45 minutes · .NET 10 · embedded SQLite · no Docker · no API key

`Agent.cs` (excerpt):

```csharp
[Job("support-ticket")]
public async Task<string> Handle(Ticket ticket, JobContext ctx, CancellationToken ct)
{
    List<ChatMessage> chat = [new(ChatRole.System, Instructions), new(ChatRole.User, ticket.Text)];

    for (var turn = 1; ; turn++)
    {
        // The model's answer is saved in your database. After a crash it is read from there:
        // the model is not called again, and you do not pay twice for the same answer.
        var reply = await ctx.RunStepAsync($"model-{turn}", step => model.GetResponseAsync(chat, desk.Options, ct));
        chat.AddRange(reply.Messages);

        var calls = reply.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (calls.Count == 0)
        {
            return reply.Text;
        }

        foreach (var (i, call) in calls.Index())
        {
            // A step is found again by its name, so the name must come out the same after a crash:
            // the number of the turn, and the place of the call in the model's answer.
            var n = $"{turn}-{i + 1}";

            // The job stops here until a person approves the refund. While it waits it is only saved
            // in your database: no process has to stay up for it, however long the person takes.
            if (call.Name == "refund")
            {
                await ctx.WaitSignalAsync($"approve-{n}");
            }

            // After a crash this step can run a second time. Its key is the same both times,
            // so the payment provider can tell it is a repeat and refunds only once.
            var result = await ctx.RunStepAsync($"tool-{n}", step => desk.RunAsync(call, step.IdempotencyKey, ct));
            chat.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
        }
    }
}
```

## The agent is one handler with a loop

A customer writes: "My espresso machine, order 1042, never arrived. I want my money back." A model reads the ticket and asks for the order. It reads the order and asks the carrier. The carrier says the parcel is lost, so the model asks for a refund. A person approves it, the money goes back, and the model writes the reply.

The loop is the whole agent. One turn asks the model, runs the tools it asked for, and adds their results to the conversation. When the model asks for no tool, its text is the reply, and the reply is the job's result.

The AI decides what to do. Acta ensures that the work is durably executed, and three lines do that part:

- `ctx.RunStepAsync($"model-{turn}", ...)` makes the model call a step. Its response is written to a row in your database before the handler reads it. When the handler runs again, the step does not call the model: it returns the stored response. You are not billed again, and the agent carries on from the decision it already made.
- `ctx.RunStepAsync($"tool-{n}", ...)` makes each tool call a step in the same way. The step hands its body `step.IdempotencyKey`, a key that stays the same for as long as the step's row does, across a crash and a restart. The tools pass it to the payment provider.
- `ctx.WaitSignalAsync($"approve-{n}")` stops before a refund until a person approves it. The job is stored as waiting. It holds no worker, no thread and no timer in memory.

The handler keeps nothing of its own. `chat` is a local list, and after a crash the loop builds it again from the recorded steps, line for line.

## One ticket, four workers, three kills

That ticket takes four model calls, three tool calls and one person. It takes seconds when the person is at their desk, and a day when they are not. Somewhere in that time a deploy restarts the process, or the machine goes away.

The program behind this page handles one ticket and kills its worker three times. Every worker is a real process, and a killed one is really killed: no shutdown handler runs and no `finally` block.

The run as its execution record, with each event under the worker that caused it. A green square is something recorded as a row in your database: a step, or the person's approval. The dashed ring is the job waiting, the dashed arrow is the refund that went out before its step was recorded, and a cross is a kill:

Drawing: The execution record of one job, support-ticket, across four workers. Worker 1 recorded model-1 and was killed before the tool of tool-1-1 ran. Worker 2 recorded tool-1-1, model-2, tool-2-1 and model-3, and was killed while the job waited at approve-3-1 for a person. A person approved while no worker ran. Worker 3 sent the refund and was killed before tool-3-1 was recorded. Worker 4 asked for the refund again with the same key, the provider moved no money, and worker 4 recorded tool-3-1 and model-4.

## Kill 1: the answer was already paid for

Worker 1 called the model, and the response was written to the row of `model-1`. Then it died. Worker 2 knew nothing about worker 1. All it had was the database. The job's row said that an attempt was under way, held by a process that no longer existed, so worker 2 took the job and ran `Handle` from its first line.

The step `model-1` had its result in a row, so its body did not run and the stored response came back. The first thing worker 2 does is the tool that the stored response asked for. Start the ticket over instead, and you pay for the model call again, and the model may decide something else the second time.

## Kill 2: nobody is running, and the job still waits

The third answer asks for a refund, so the handler reaches `WaitSignalAsync`. The job is stored as suspended and worker 2 lets go of it. Then worker 2 is killed, and that interrupts nothing: a waiting job is not parked inside a process.

The person approves while no worker exists. The approval is one call, `RaiseSignalAsync`, from a process that opens the same database and runs no worker. The job becomes ready, in line for whichever worker comes next. The person could have taken a week, and the deploys in that week would not have mattered.

## Kill 3: the refund went out, and its row did not

This is the kill that costs money. The provider has accepted the refund, and worker 3 dies before the step `tool-3-1` is recorded.

Worker 4 finds that `tool-3-1` started and never finished, so it runs the step again and asks the provider for the refund a second time. Here the rows alone are not enough: Acta cannot know whether a call left the building before the process died. What it does is hand the second call the first call's key, so the provider can tell a repeat from a new request:

`Program.cs` (excerpt):

```csharp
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
```

The provider has seen the key, so it moves no money and answers with the first receipt. A payment provider that takes an idempotency key works the same way: a repeated key gets the first answer.

## Three tools the model may ask for

`Tools.cs`:

```csharp
using Microsoft.Extensions.AI;

namespace AiAgent;

/// <summary>The three tools the model may ask for, and the code that runs each one.</summary>
public sealed class SupportTools(WorkerRun run, PaymentProvider payments)
{
    // Declarations only: they tell the model which tools exist and what each one takes, and they cannot be invoked.
    // The handler runs every call itself, one step each.
    public ChatOptions Options { get; } =
        new()
        {
            Tools =
            [
                Declare((string orderId) => "", "look_up_order", "Finds an order by its number."),
                Declare((string tracking) => "", "ask_carrier", "Asks the carrier where a parcel is."),
                Declare((string orderId, string amount) => "", "refund", "Refunds an order to the card that paid for it."),
            ],
        };

    private static AITool Declare(Delegate signature, string name, string description) =>
        AIFunctionFactory.Create(signature, name, description).AsDeclarationOnly();

    public async Task<string> RunAsync(FunctionCallContent call, string idempotencyKey, CancellationToken ct)
    {
        run.KillWorkerBeforeFirstTool();
        return call.Name switch
        {
            "look_up_order" => Say(call, $"Order {Text(call, "orderId")}: one espresso machine, 189.00 EUR, parcel ZX-77."),
            "ask_carrier" => Say(call, $"Parcel {Text(call, "tracking")}: lost in transit, no delivery."),
            "refund" => await payments.RefundAsync(Text(call, "orderId"), Text(call, "amount"), idempotencyKey, ct),
            _ => $"There is no tool named {call.Name}.",
        };
    }

    // An argument is a string while the model's answer is fresh, and JSON once it has been read back from its row.
    private static string Text(FunctionCallContent call, string name) => call.Arguments?[name]?.ToString() ?? "";

    private string Say(FunctionCallContent call, string result)
    {
        run.Say($"{call.Name} -> {result}");
        return result;
    }
}
```

`Options` tells the model which tools exist and what each one takes. The three entries are declarations: `AsDeclarationOnly()` makes a tool that describes itself and cannot be invoked. Many agent samples hand the model functions that a library invokes for it, inside the model call. Here the handler is the loop, so that every tool call is its own step with its own row.

`RunAsync` is what a tool step runs. Looking up the order and asking the carrier only read, so running them twice harms nobody. The refund moves money, so it takes the step's key along.

Name a step by the turn and the call's place in it, as the handler does, and not by the model's own call id. An Acta name is letters, digits, dashes and dots, with case ignored. A call id is the provider's to format: many carry an underscore, which fails the job at once.

## Run it

With a clone of the repository, one command handles the ticket:

```bash
git clone https://github.com/acta-dotnet/acta
cd acta
dotnet run --project learn/tutorials/ai-agent
```

```output
Kill 1: the worker dies after the first model response is recorded
[worker 1] model call 1 -> asks for look_up_order
[worker 1] model-1 is recorded and no tool has run yet; pulling the power cord now...
[worker 1] gone. Starting worker 2 on the same database...
[worker 2] look_up_order -> Order 1042: one espresso machine, 189.00 EUR, parcel ZX-77.
[worker 2] model call 2 -> asks for ask_carrier
[worker 2] ask_carrier -> Parcel ZX-77: lost in transit, no delivery.
[worker 2] model call 3 -> asks for refund
Kill 2: the worker dies while the job waits for a person
[desk] Suspended, waiting for signal "approve-3-1".
[desk] worker 2 is killed. No worker is running, and the job still waits.
[desk] a person approves: signal approve-3-1 is Applied, and the job is Ready
Kill 3: the worker dies after the refund went out, before its step is recorded
[worker 3] refund -> 189.00 EUR goes back to the card for order 1042
[worker 3] the refund went out and its step is not recorded yet; pulling the power cord now...
[worker 3] gone. Starting worker 4 on the same database...
[worker 4] refund -> the provider has seen this key and moves no money
[worker 4] model call 4 -> writes the reply
reply: Your espresso machine was lost in transit. We have refunded 189.00 EUR to your card.
model calls paid for: 4; refunds: 1
database: acta-tutorial/ticket-908b3719/support.db
```

Your ticket id will differ; everything else should match. Worker 2 prints no `model call 1`, because it read that answer from its row. The line `[desk] Suspended, waiting for signal "approve-3-1".` is Acta's own answer to "what is this job doing?", read from the database with `ExplainAsync`. The last line but one is the whole story: four processes worked on the ticket, the model was paid four times for four answers, and the money moved once.

The model in this program is a stand-in that gives the same four answers on every run. That is why the run needs no API key and prints the same lines each time. The stand-in implements `IChatClient`, the model interface of Microsoft.Extensions.AI, and the agent only ever sees that interface.

> ### Look at the rows yourself
>
> The run names its database: a SQLite file under the folder you ran from. Open it with any SQLite tool and run this query.
>
> ```sql
> SELECT step_name,
>        started_execution_number AS started,
>        recorded_execution_number AS recorded
> FROM acta_steps_view
> ORDER BY started, step_name;
> ```
>
> Or read it here. This is what the query returns:
>
> | step_name | started | recorded |
> | --- | --- | --- |
> | model-1 | 1 | 1 |
> | tool-1-1 | 1 | 2 |
> | model-2 | 2 | 2 |
> | model-3 | 2 | 2 |
> | tool-2-1 | 2 | 2 |
> | tool-3-1 | 3 | 4 |
> | model-4 | 4 | 4 |
>
> An execution is one run of the handler, and there were four, one in each worker. `model-1` was recorded in execution 1 and read back in the three after it. `tool-3-1` started in execution 3 and was recorded in execution 4: those are the two refund requests, and the provider's key made them one refund. Add the column `result_text` to read what each step returned: the model's four answers and the three tool results, as JSON. On PostgreSQL and SQL Server the view is `acta.steps_view`, and the same query runs in psql or SSMS.

## What Acta promises here, and what stays yours

Acta's part:

- A step that finished has its result in a row, and it does not run again. A model response you paid for is read back, however often the handler runs.
- A waiting job is a row. It holds no worker, and its signal can arrive while no worker is running.
- A step that did not finish runs again, with the same `step.IdempotencyKey`.
- A job that loses its worker is taken back by another one. Nobody has to notice and restart it.
- A model call that throws fails the attempt, and the job is retried with a growing delay. The steps already recorded are not run again.

Your part:

- A step can run more than once. The refund moves money once only because the provider honours the key. A tool that changes something has to pass the key on, or be safe to repeat.
- A model call can run more than once too. If the worker dies while the call is under way, or after the answer arrived and before its row was written, the next worker calls the model again. You pay again, and the answer may differ. No tool ran on the lost answer, because the handler does not reach a tool before the response is recorded.
- The model's arguments are the model's. The refund amount in this program is what the model asked for. Before money moves, check it in the tool against the order, and show it to the person who approves.
- The approval here can only say yes. A real desk sends its decision with the signal, the handler reads it with `WaitSignalAsync<T>`, and a refusal goes back to the model as the tool's result. Give the wait a time limit as well, so that a ticket nobody looks at does not wait for good.
- The handler runs again from its first line. Code outside a step runs every time, so a model call or a tool call never belongs outside one.
- The names are stored with the work: the job name `support-ticket`, the namespace `support`, and the step and signal names. Treat the job name and the namespace as permanent once jobs exist under them, and do not change how the steps are named while tickets are under way.
- The conversation is in your database. Each model response and each tool result is stored as JSON, which is what makes the job recoverable. This agent stores text and tool calls. If your model returns something else, such as images, check that it reads back the way you need before you rely on it.

## Build it yourself in an empty folder

You need the .NET 10 SDK. Nothing else: the database is a file, and there is no server to install.

```bash
dotnet new console -n AiAgent
cd AiAgent
dotnet add package Acta.Sqlite --prerelease
dotnet add package Microsoft.Extensions.AI.Abstractions
```

The first package brings Acta, its SQLite provider and the SQLite engine. The second is the model interface and its message types. It contains no model and no agent loop.

Three files. `Agent.cs` holds the handler from the top of this page:

`Agent.cs`:

```csharp
using Acta;
using Microsoft.Extensions.AI;

namespace AiAgent;

public sealed record Ticket(string Id, string Text);

public sealed class SupportAgent(IChatClient model, SupportTools desk)
{
    private const string Instructions =
        "You answer support tickets for a shop. Look the order up, ask the carrier where the parcel is, "
        + "refund what never arrived, then write the customer a short reply.";

    [Job("support-ticket")]
    public async Task<string> Handle(Ticket ticket, JobContext ctx, CancellationToken ct)
    {
        List<ChatMessage> chat = [new(ChatRole.System, Instructions), new(ChatRole.User, ticket.Text)];

        for (var turn = 1; ; turn++)
        {
            // The model's answer is saved in your database. After a crash it is read from there:
            // the model is not called again, and you do not pay twice for the same answer.
            var reply = await ctx.RunStepAsync($"model-{turn}", step => model.GetResponseAsync(chat, desk.Options, ct));
            chat.AddRange(reply.Messages);

            var calls = reply.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                return reply.Text;
            }

            foreach (var (i, call) in calls.Index())
            {
                // A step is found again by its name, so the name must come out the same after a crash:
                // the number of the turn, and the place of the call in the model's answer.
                var n = $"{turn}-{i + 1}";

                // The job stops here until a person approves the refund. While it waits it is only saved
                // in your database: no process has to stay up for it, however long the person takes.
                if (call.Name == "refund")
                {
                    await ctx.WaitSignalAsync($"approve-{n}");
                }

                // After a crash this step can run a second time. Its key is the same both times,
                // so the payment provider can tell it is a repeat and refunds only once.
                var result = await ctx.RunStepAsync($"tool-{n}", step => desk.RunAsync(call, step.IdempotencyKey, ct));
                chat.Add(new(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            }
        }
    }
}
```

`Tools.cs` is the file shown above. `Program.cs` is the rest of the program, and you can paste it without studying it: it starts the four workers, plays the person who approves, holds the kill points, and stands in for the model and the payment provider.

`Program.cs`:

```csharp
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

    // The ticket's id is the idempotency key, so a ticket that arrives again finds the job it already has.
    var text = "My espresso machine, order 1042, never arrived. I want my money back.";
    await worker.Jobs.EnqueueAsync(new Ticket(workerTicket, text), o => o.IdempotencyKey(workerTicket));

    // A worker runs until the ticket is answered, or until it is killed.
    _ = await worker.Jobs.WaitAsync(JobLookup.ByIdempotencyKey("support", workerTicket), TimeSpan.FromMinutes(1));
    return;
}

// Started plainly, it is the desk: it starts the workers, kills one of them, and plays the person who approves.
var ticket = $"ticket-{Guid.NewGuid().ToString("N")[..8]}";
var job = JobLookup.ByIdempotencyKey("support", ticket);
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

        public int Refunds() => File.Exists(_refunds) ? File.ReadLines(_refunds).Count() : 0;
    }
}
```

```bash
dotnet run
```

Two things in `Program.cs` are Acta's. `ActaHost.OpenSqliteAsync` opens the SQLite file, creates Acta's tables the first time, and starts a worker for the jobs in this project. `SupportJobs` is a class you did not write: at build time Acta's source generator lists every `[Job]` method in the project under the namespace in `[assembly: JobNamespace("support")]`.

Every worker enqueues the ticket with the ticket's id as its idempotency key, so the first worker creates the job and each later one finds it. If your help desk delivers a ticket twice, the customer still gets one agent. A run that stops early leaves no process behind for long: a worker ends by itself after a minute.

## From this program to your application

**A real model.** In `Program.cs`, `AddSingleton<IChatClient, ScriptedModel>()` is the line that says which model answers. Register your provider's `IChatClient` there, and the handler does not change. The count of model calls in the last lines of the run is the stand-in's own, so take it out of that line as well. [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai) is the interface, and each model provider's own package supplies the client. A real model does not follow a script, so take the two kill points out of the work, or expect them to land wherever its answers lead.

**A real payment provider.** Send `step.IdempotencyKey` as the provider's idempotency key, as `PaymentProvider` receives it here.

**A real approval desk.** `RaiseSignalAsync` is a call on `IJobs`, the same interface that enqueues. An approval screen calls it from an HTTP endpoint, with the job found by the ticket's id as it is here.

**The database and the host.** Swap the SQLite file for the database your application already has, `UsePostgres` or `UseSqlServer` with your connection string. A web application registers Acta with `builder.Services.AddActa(...)` and runs its workers inside the app. On a server database, a dead worker's job comes back when its lease runs out, since workers on other machines cannot see a process end.

## Where to go next

- [Survive a triple-double](/learn/triple-double): the same two crash windows on a smaller job.
- [Wait for an approval without holding a worker](/learn/204-wait-signal.md): a signal that carries the person's decision.
- [Hold a sign-up until the email is confirmed](/learn/221-pending-signup.md): a wait with a time limit.
- [Charge a card once with the step's idempotency key](/learn/225-step-idempotency-key.md): the kill inside a step, as its own program.
- [Compensate when the last attempt fails](/learn/210-step-retry.md): what happens when a step keeps failing.
- [Start a job from an HTTP endpoint and poll it](/learn/024-aspnet-enqueue-api.md): the ticket arriving over HTTP.
- [Recover the work of a killed worker](/learn/705-worker-crash-recovery.md): the same crash on PostgreSQL or SQL Server.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/tutorials/ai-agent)

Verified with every Acta release

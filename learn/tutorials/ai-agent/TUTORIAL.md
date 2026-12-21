# Build an AI agent that survives crashes without refunding twice

Durable AI execution with .NET, Microsoft.Extensions.AI and Acta. No message broker. No orchestration server. No dedicated agent framework.

About 45 minutes · .NET 10 · embedded SQLite · no Docker · no API key

<!-- learn: The handler -->

## The agent is one handler with a loop

A customer writes: "My espresso machine, order 1042, never arrived. I want my money back." A model reads the ticket and asks for the order. It reads the order and asks the carrier. The carrier says the parcel is lost, so the model asks for a refund. A person approves it, the money goes back, and the model writes the reply.

The loop is the whole agent. One turn asks the model, runs the tools it asked for, and adds their results to the conversation. When the model asks for no tool, its text is the reply, and the reply is the job's result.

The AI decides what to do. Acta ensures that the work is durably executed, and three lines do that part:

- `ctx.RunStepAsync($"model-{turn}", ...)` makes the model call a step. Its response is written to a row in your database before the handler reads it. When the handler runs again, the step does not call the model: it returns the stored response. You are not billed again, and the agent carries on from the decision it already made.
- `ctx.RunStepAsync($"tool-{n}", ...)` makes each tool call a step in the same way. The step hands its body `step.IdempotencyKey`, a key made from the job and the step's name, so it is the same every time the step runs, across a crash and a restart. The tools pass it to the payment provider.
- `ctx.WaitSignalAsync($"approve-{n}")` stops before a refund until a person approves it. The job is stored as waiting. It holds no worker, no thread and no timer in memory.

The handler keeps nothing of its own. `chat` is a local list, and after a crash the loop builds it again from the recorded steps, line for line.

## One ticket, four workers, three kills

That ticket takes four model calls, three tool calls and one person. It takes seconds when the person is at their desk, and a day when they are not. Somewhere in that time a deploy restarts the process, or the machine goes away.

The program behind this page handles one ticket and kills its worker three times. Every worker is a real process, and a killed one is really killed: no shutdown handler runs and no `finally` block.

The run as its execution record, with each event under the worker that caused it. A green square is something recorded as a row in your database: a step, or the person's approval. The dashed ring is the job waiting, the dashed arrow is the refund that went out before its step was recorded, and a cross is a kill:

<!-- learn: run.svg -->

## Kill 1: the answer was already paid for

Worker 1 called the model, and the response was written to the row of `model-1`. Then it died. Worker 2 knew nothing about worker 1. All it had was the database. The job's row said that an attempt was under way, held by a process that no longer existed, so worker 2 took the job and ran `Handle` from its first line.

The step `model-1` had its result in a row, so its body did not run and the stored response came back. The first thing worker 2 does is the tool that the stored response asked for. Start the ticket over instead, and you pay for the model call again, and the model may decide something else the second time.

## Kill 2: nobody is running, and the job still waits

The third answer asks for a refund, so the handler reaches `WaitSignalAsync`. The job is stored as suspended and worker 2 lets go of it. Then worker 2 is killed, and that interrupts nothing: a waiting job is not parked inside a process.

The person approves while no worker exists. The approval is one call, `RaiseSignalAsync`, from a process that opens the same database and runs no worker. The job becomes ready, in line for whichever worker comes next. The person could have taken a week, and the deploys in that week would not have mattered.

## Kill 3: the refund went out, and its row did not

This is the kill that costs money. The provider has accepted the refund, and worker 3 dies before the step `tool-3-1` is recorded.

Worker 4 finds no result for `tool-3-1`: a step's row is written when the step succeeds, and this one never got that far. So it runs the step again and asks the provider for the refund a second time. Here the rows alone are not enough: Acta cannot know whether a call left the building before the process died. What it does is hand the second call the first call's key, so the provider can tell a repeat from a new request:

<!-- learn: The provider refunds once for each key -->

The provider has seen the key, so it moves no money and answers with the first receipt. A payment provider that takes an idempotency key works the same way: a repeated key gets the first answer.

## Three tools the model may ask for

<!-- learn: Tools.cs -->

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
>        recorded_execution_number AS execution
> FROM acta_steps_view
> ORDER BY execution, step_name;
> ```
>
> Or read it here. This is what the query returns:
>
> | step_name | execution |
> | --- | --- |
> | model-1 | 1 |
> | model-2 | 2 |
> | model-3 | 2 |
> | tool-1-1 | 2 |
> | tool-2-1 | 2 |
> | model-4 | 4 |
> | tool-3-1 | 4 |
>
> An execution is one run of the handler, and there were four, one in each worker; `execution` is the one that recorded the step. `model-1` was recorded in execution 1 and read back in the three after it. Execution 3 recorded nothing: it sent the refund request and was killed before `tool-3-1` was recorded, and execution 4 asked again and recorded it. Those are the two refund requests, and the provider's key made them one refund. Add the column `result_text` to read what each step returned: the model's four answers and the three tool results, as JSON. On PostgreSQL and SQL Server the view is `acta.steps_view`, and the same query runs in psql or SSMS.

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
dotnet add package Acta.Sqlite
dotnet add package Microsoft.Extensions.AI.Abstractions
```

The first package brings Acta, its SQLite provider and the SQLite engine. The second is the model interface and its message types. It contains no model and no agent loop.

Three files. `Agent.cs` holds the handler from the top of this page:

<!-- learn: Agent.cs, folded -->

`Tools.cs` is the file shown above. `Program.cs` is the rest of the program, and you can paste it without studying it: it starts the four workers, plays the person who approves, holds the kill points, and stands in for the model and the payment provider.

<!-- learn: Program.cs, folded -->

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
- [Wait for an approval without holding a worker](../../200-durable-execution/204-wait-signal/): a signal that carries the person's decision.
- [Hold a sign-up until the email is confirmed](../../200-durable-execution/221-pending-signup/): a wait with a time limit.
- [Charge a card once with the step's idempotency key](../../200-durable-execution/225-step-idempotency-key/): the kill inside a step, as its own program.
- [Compensate when the last attempt fails](../../200-durable-execution/210-step-retry/): what happens when a step keeps failing.
- [Start a job from an HTTP endpoint and poll it](../../000-fundamentals/024-aspnet-enqueue-api/): the ticket arriving over HTTP.
- [Recover the work of a killed worker](../../700-topology-and-deployment/705-worker-crash-recovery/): the same crash on PostgreSQL or SQL Server.

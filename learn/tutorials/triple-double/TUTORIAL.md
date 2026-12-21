# Survive a triple-double

Kill a worker in the middle of a job and watch another one finish it. A highlight clip, a push to a million phones and a record book entry each happen once.

About 30 minutes · .NET 10 · embedded SQLite · no Docker

<!-- learn: Party.cs -->

## One job with three steps

Number 77 gets his tenth assist. He now has double digits in points, rebounds and assists: a triple-double. Your app has three things to do, and `Celebrate` does them in order: cut the highlight clip, push it to a million phones, write the game into the record book.

Each `RunStepAsync` is one of them. A step runs its lambda, and its result is written to a row in your database before the handler goes on to the next line. When the handler runs again, a step whose result is already in its row does not run its lambda: it returns the stored result.

The handler is ordinary C#. There is no state machine to draw and no message to publish between the steps. The order of the work is the order of the lines.

## Kill the worker between two steps

The machine that runs this dies after the second step. The clip is cut and the phones have buzzed, but the record book knows nothing. Run everything again, and a million phones buzz twice. Run nothing, and the record book never hears about the game.

`run.KillWorkerHere()` is that moment. The program behind this page starts a worker as a real process and kills it at that line: no shutdown handler runs and no `finally` block. Then it starts a second worker on the same database.

The game as its execution record, with each event under the worker that caused it. A green square is a step recorded as a row in your database, and the cross is the kill:

<!-- learn: game-1.svg -->

Worker 2 knew nothing about worker 1. All it had was the database. The job's row said that an attempt was under way, held by a process that no longer existed, so worker 2 took the job and ran `Celebrate` from its first line. `cut-highlight` and `push-fans` had their results in rows, so their lambdas did not run and the stored clip came back. `update-record-book` had never started, so it ran.

## Kill it at a worse moment: the push went out, and its row did not

The first kill came at a comfortable moment, after a step was recorded. The second one does not. The gateway has accepted the push, the phones are buzzing, and the worker dies before `push-fans` is recorded.

The second game as its execution record. The push goes out, the kill falls before `push-fans` is recorded, and worker 2 records the step that worker 1 started:

<!-- learn: game-2.svg -->

Worker 2 finds no result for `push-fans`: a step's row is written when the step succeeds, and this one never got that far. So it runs the step again and calls the gateway a second time. Here the rows alone are not enough: Acta cannot know whether a call left the building before the process died. What it does is hand the second call the first call's key. `step.IdempotencyKey` is made from the job and the step's name, so it is the same every time the step runs, across a crash and a restart, and the other side can tell a repeat from a new request:

<!-- learn: The gateway sends once for each key -->

The gateway has seen the key, so it sends nothing, and the phones buzz once. Real providers work the same way: a payment API takes an idempotency key, and your own table can take the key as a unique column.

## Run it

With a clone of the repository, one command plays both games:

```bash
git clone https://github.com/acta-dotnet/acta
cd acta
dotnet run --project learn/tutorials/triple-double
```

```output
Game 1: the worker dies after the push is recorded
[worker 1] cut-highlight -> rendered https://clips.example/game-3e447b3b/no-77.mp4
[worker 1] push-fans -> buzzed a million phones: "#77 did it again" (https://clips.example/game-3e447b3b/no-77.mp4)
[worker 1] cut-highlight and push-fans are recorded; pulling the power cord now...
[worker 1] gone. Starting worker 2 on the same database...
[worker 2] update-record-book -> logged #77: 34p / 12r / 11a
job: Succeeded; pushes sent: 1
database: acta-tutorial/game-3e447b3b/party.db
Game 2: the worker dies after the push went out, before it is recorded
[worker 1] cut-highlight -> rendered https://clips.example/game-765c3e68/no-77.mp4
[worker 1] push-fans -> buzzed a million phones: "#77 did it again" (https://clips.example/game-765c3e68/no-77.mp4)
[worker 1] the push went out and its step is not recorded yet; pulling the power cord now...
[worker 1] gone. Starting worker 2 on the same database...
[worker 2] push-fans -> the gateway has seen this key and sends nothing
[worker 2] update-record-book -> logged #77: 34p / 12r / 11a
job: Succeeded; pushes sent: 1
database: acta-tutorial/game-765c3e68/party.db
The worker didn't make it. The party did.
```

Your game ids will differ; everything else should match. In the first game, worker 2 prints no `cut-highlight` line and no `push-fans` line, because it ran neither. In the second it calls the gateway, and the gateway sends nothing. Both games end with one push sent.

> ### Look at the rows yourself
>
> Each game names its database: a SQLite file under the folder you ran from. Open it with any SQLite tool and run this query.
>
> ```sql
> SELECT step_name,
>        recorded_execution_number AS execution,
>        result_text AS result
> FROM acta_steps_view
> ORDER BY execution, step_name;
> ```
>
> Or read it here. This is what the query returns for the second game:
>
> | step_name | execution | result |
> | --- | --- | --- |
> | cut-highlight | 1 | `{"url":"https://clips.example/game-765c3e68/no-77.mp4"}` |
> | push-fans | 2 | NULL |
> | update-record-book | 2 | NULL |
>
> `execution` is the attempt that recorded the step. `push-fans` left no row in execution 1, where the kill fell, and was recorded in execution 2; in the first game the same query shows it under execution 1. The clip's address under `result` is what worker 2 got back without cutting a second clip. On PostgreSQL and SQL Server the view is `acta.steps_view`, and the same query runs in psql or SSMS.

## What Acta promises here, and what stays yours

Acta's part:

- A step that finished has its result in a row, and it does not run again. It returns what it returned the first time.
- A step that did not finish runs again, with the same `step.IdempotencyKey`.
- A job that loses its worker is taken back by another one. Nobody has to notice and restart it.
- An enqueue with an idempotency key that already has a job finds that job.

Your part:

- A step can run more than once. A call that must not happen twice has to pass the key on to a system that honours it, or be safe to repeat. `cut-highlight` passes no key: kill the worker inside it and a second clip is rendered, which costs a little and harms nobody.
- The handler runs again from its first line. Code outside a step runs every time, so anything that must not repeat belongs inside one.
- The names are stored with the work. The job name `triple-double`, the namespace `triple-double` and the three step names are how a handler that runs again finds what it already did. Rename a step while jobs are under way and it runs again for each of them. Treat the job name and the namespace as permanent once jobs exist under them.
- `StatLine` is stored as the job's input. Add a field as optional or with a default; a renamed or retyped field needs a new job name while the old jobs finish.

## Build it yourself in an empty folder

You need the .NET 10 SDK. Nothing else: the database is a file, and there is no server to install.

```bash
dotnet new console -n TripleDouble
cd TripleDouble
dotnet add package Acta.Sqlite
```

Create `Party.cs` with the handler from the top of this page. Then replace `Program.cs` with the rest of the program. You can paste it without studying it: it starts the two workers of each game, holds the two kill points, and stands in for the video service, the push provider and the record book.

<!-- learn: Program.cs, folded -->

```bash
dotnet run
```

Two things in it are Acta's. `ActaHost.OpenSqliteAsync` opens the SQLite file, creates Acta's tables the first time, and starts a worker for the jobs in this project. `TripleDoubleJobs` is a class you did not write: at build time Acta's source generator lists every `[Job]` method in the project under the namespace in `[assembly: JobNamespace("triple-double")]`.

Each worker enqueues the game with the game id as its idempotency key, so worker 2's enqueue finds the job that worker 1 made and starts no second party.

## From this program to your application

Three things change when this leaves your machine.

**The database.** Swap the SQLite file for the database your application already has: `UsePostgres` or `UseSqlServer` with your connection string. The handler does not change.

**How fast a dead worker's job comes back.** On SQLite, a starting worker sees that a process on the same machine has ended and takes its jobs at once. On a server database, workers on other machines cannot see that, so a job comes back when the dead worker's lease runs out.

**The host.** A web application registers Acta with `builder.Services.AddActa(...)` and runs its workers inside the app, next to the HTTP endpoints, with a dashboard that shows every job. The first project tutorial builds that.

## Where to go next

- [Build a report service that survives a crash](/learn/first-project): the same idea in an ASP.NET Core app, with the dashboard, retries and a schedule.
- [Charge a card once with the step's idempotency key](../../200-durable-execution/225-step-idempotency-key/): the kill inside a step, as its own program.
- [Recover the work of a killed worker](../../700-topology-and-deployment/705-worker-crash-recovery/): the same crash on PostgreSQL or SQL Server.
- [Save a record and start its job in one transaction](../../000-fundamentals/029-enqueue-in-transaction/): no order without its job, and no job without its order.
- [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

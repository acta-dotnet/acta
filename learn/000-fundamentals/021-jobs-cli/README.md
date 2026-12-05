<!-- engineering-lab
lab: can-your-worker-binary-be-the-admin-cli
also-labs: can-jobs-explain-themselves, can-you-step-into-a-job-by-ref
views: jobs_view, events_view, checkpoints_view
alternatives: separate-admin-tool, dashboard, direct-sql, embedded-cli
-->

# Engineering Lab: the worker binary is its own admin tool

## The problem

A separate job-admin application can drift from the worker's manifest, dependency injection, provider,
and deployment version. A status alone also does not explain how the job arrived there or what an
operator should do next.

## Common approaches

- Build and deploy a separate administration tool.
- Operate only through a dashboard.
- Query SQL directly and interpret runtime codes by hand.
- Switch the application binary into a CLI mode using its real registration.

## Why this design

Starting the same app with `jobs ...` invokes Acta's embedded CLI before normal workload code. It uses
the app's actual namespace, manifest, and database. This lab leaves a job suspended on a signal so
`info`, `events`, `explain`, and `debug` have meaningful evidence to inspect.

## Trade-offs

Operators need access to the application artifact and its configuration/secrets. CLI availability is
tied to that deployment, and direct mutation still needs organizational authorization and audit policy.

## Run the experiment

Terminal 1:

```bash
dotnet run --project learn/000-fundamentals/021-jobs-cli
```

Use the printed job ref in terminal 2:

```bash
dotnet run --project learn/000-fundamentals/021-jobs-cli -- jobs info <job-ref>
dotnet run --project learn/000-fundamentals/021-jobs-cli -- jobs events <job-ref>
dotnet run --project learn/000-fundamentals/021-jobs-cli -- jobs explain <job-ref>
dotnet run --project learn/000-fundamentals/021-jobs-cli -- jobs debug <job-ref> --break
```

## Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

`info` is the current snapshot, `events` is the path to it, `explain` interprets durable state and gives
operator guidance, and direct `jobs_view` SQL is the evidence below all three. The CLI and views are
operator surfaces; application code should normally call `IJobs`.

## Break it

Stop terminal 1. Run `info`, `events`, and `explain` again from the same configured store. Reads do not
need the original worker process. Compare that with `debug`, a mutation: it restarts a job that is not `Ready` (reason
`cli debug`, failure budget reset), then claims and executes it in-process. It refuses an `Executing`
job, and may report a laned job `Blocked` behind its lane's head instead of running it.

## When not to use

Prefer a centrally authorized control plane when operators cannot safely receive application secrets or
artifacts. Prefer the dashboard for broad visual triage and automation APIs for repeatable fleet actions.

## Source trail

- [The related Engineering Lab](../../../docs/engineering-labs.md)
- [The explanation Engineering Lab](../../../docs/engineering-labs.md)
- [The persisted-debugging Engineering Lab](../../../docs/engineering-labs.md)
- [`jobs-cli.cs`](./jobs-cli.cs)
- [`CliCommandRunner.cs`](../../../src/Acta/Cli/CliCommandRunner.cs)
- [`ExplainJobHandler.cs`](../../../src/Acta/Operations/Jobs/ExplainJob/ExplainJobHandler.cs)

## Remember

- The command runs against the app's own database and exits without starting a worker. Code before the host starts still runs under a command, so keep startup work in an `IHostedService` registered after `UseActa`, which a command exits before.
- Start with `explain` for anything stuck, waiting, or failed.
- `"legal-approval"` names the signal a review waits on, and the command line raises it by that name. A renamed signal is a different signal, so let the waiting jobs finish before you rename it.
- A job that waits for a signal or a timer can stay stored for days. The name in `[Job("review-document")]` and the namespace in `[assembly: JobNamespace("jobs-cli")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ReviewDocument` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `review-document-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

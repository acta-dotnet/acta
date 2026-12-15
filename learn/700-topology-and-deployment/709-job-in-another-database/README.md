# How to start a job in another Acta database

## Remember

- A database `orders` reaches through `AddLedger` belongs to the application that deploys to it. `orders` never migrates it, deploys nothing to it and runs no worker on it: a job enqueued through `For` is one that application deployed, and its workers run it.
- `For` takes a name given to `AddLedger` on a line with a provider, here `l.UseSqlite(...)`. A name not given to `AddLedger`, the name of the host's own database included, throws `ArgumentException`.
- Nothing connects at startup. The first call that connects checks that this build reads the other database's schema and that the database answers to the name. When either check fails, the call throws `InvalidOperationException`, and the next call checks again, so a database deployed or named meanwhile is reached with no restart.
- The enqueue wakes none of the other application's workers. They find the job at their next poll, which an idle worker makes at least every `Advanced.SafetyPollInterval`, 1 second by default.
- A ref the other database hands out is addressed to it (`job_...@ai`), and the host's own database refuses it with `LedgerMismatchException`. A ref in a job's result is stored bare and reads back bare, so the handler returns the address as text.
- A host's `LedgerName` names its database at the host's deploy, a start under `MigrateOnStartup` included, and the database keeps the first name it is given: every ref it hands out carries it, there is no rename, and a host configured with another name is refused. This program's databases are `acta-job-in-another-database-orders.db` and `acta-job-in-another-database-ai.db` in the temp folder; delete them to start over.
- A retry runs the handler again, and its enqueue with it. The idempotency key, built from the handler's own `ctx.JobRef.Bare`, answers the job the first attempt started.
- The names in `[Job("publish-product")]` and `[Job("write-description")]` and the namespaces `"orders"` and `"ai"` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `WriteDescription` is stored with each job as its input: `orders` writes it and `ai` reads it. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `write-description-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**`ai` is stopped when the handler of `orders` enqueues its job. What happens?**

- The enqueue throws, since nothing of `ai` answers
- The job is stored in the `ai` database and runs once a worker of `ai` starts
- A worker of `orders` runs the job instead

<details><summary>Answer</summary>

The job is stored in the `ai` database and runs once a worker of `ai` starts. The enqueue writes a row in that database and calls no process of `ai`, so it succeeds while the database answers. `orders` runs no worker on a database it reaches through `AddLedger`, so the job waits for a worker of `ai`, which finds it at its first poll.

</details>

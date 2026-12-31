# How to save your own rows and a step in one transaction

## Remember

- Ask for the database inside `ctx.RunStepAsync`. The stock update and the step's record commit together. A replay returns the stored result and skips the update.
- Await `step.GetDbConnectionAsync()` and `step.GetDbTransactionAsync()` and pass the transaction to every command. The first database call opens the connection and begins the transaction. PostgreSQL and SQL Server await the pool without holding a thread, while SQLite performs synchronous database work.
- Dispose commands you create and leave the connection, transaction and commit to Acta. An early commit can leave a write without a record.
- Await every operation before returning. Acta runs its own calls in order and waits for those already submitted, including enqueues and sequence numbers. Run your own commands one at a time. A helper that calls the step after the body returns gets `ObjectDisposedException`.
- `await step.EnqueueAsync(label, o => o.CorrelationKey(order.Flavour))` submits the label job on the step's transaction. A new job becomes visible at commit and Acta then tries to wake a worker. A repeated idempotency key can identify a job that already exists.
- Let an error leave the body to roll back. If you catch a failed enqueue and return, the stock update commits without the label job. Return a finished value.
- Before the first database ask a wait can suspend the job and a write on its own survives a rollback. From that ask, do only database work. Acta refuses job operations on `ctx` and enqueues without the step's transaction. A refused call throws `InvalidOperationException`. If uncaught, it follows the usual retry policy. `ctx.JobRef`, `ctx.ExecutionNumber` and `ctx.CancellationToken` stay readable.
- `recordStart: true` commits a pending start before the body runs and still allows retries. `atMostOnce: true` always stores a start and forbids suspension. A known failure then rolls back the writes before Acta records the failure. A start still pending on re-entry interrupts the step.
- The transaction covers the database Acta uses and nothing else, and the body can run more than once. A call to a provider goes above the body's first ask and carries `step.IdempotencyKey`, as in [charge a card once with the step's idempotency key](../225-step-idempotency-key/). Until that line the step holds no connection, however long the call takes.
- Keep what follows that line short. The open transaction holds its locks until the commit, and on SQLite it holds the database's one write lock, so every other write to that database waits for it.
- The tables have to live in the database Acta uses. Guard a write to another database with `step.IdempotencyKey` in a unique column.
- When the commit throws, `RunStepAsync` throws `OutcomeUnknownException` and the attempt ends. The next attempt replays a stored success. If the commit did not land, it runs the body again unless `atMostOnce` left a pending start.
- With `Acta.EntityFrameworkCore`, [save through your DbContext on a step's transaction](../228-database-step-ef-core/).
- `"take-from-shelf"` names the step's record. Rename it and the step is a new one, whose body runs again in a job that had finished the old one.
- The names in `[Job("pick-order")]` and `[Job("print-label")]` and the namespace in `[assembly: JobNamespace("database-step")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PickOrder` and `PrintLabel` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `pick-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**What does the retry find if the first attempt takes three tubs from a shelf of ten, enqueues a label job and throws inside the step?**

- Seven tubs and one label job
- Ten tubs and no label job
- Seven tubs and no label job

<details><summary>Answer</summary>

Ten tubs and no label job. The body wrote both on the step's transaction, which Acta commits only when the body returns, so the throw rolled both back with it.

</details>

**Why does the third attempt take no more tubs if the second attempt threw after the step?**

- The shelf's table refuses a second update
- The step's record committed with the tubs, so the step answers its stored result and the body does not run
- The job's retry skips every step

<details><summary>Answer</summary>

The step's record committed with the tubs, so the step answers its stored result and the body does not run. The record and the write are one commit: an attempt finds both and replays the step, or finds neither and runs the body.

</details>

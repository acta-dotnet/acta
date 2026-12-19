# How to save your own rows and a step in one transaction

## Remember

- `ctx.RunDbStepAsync` commits what its body writes together with the step's record: both are stored, or neither is. A write no retry may repeat, such as taking from a stock count or a balance, needs no table of applied keys.
- The first read of `step.Transaction` or `step.Connection` opens a connection to the database Acta uses and begins the transaction. Pass `step.Transaction` with every command of the body.
- Acta ends the transaction. A body that commits, rolls back or disposes it fails the step with `StepFailedException`, which ends the job.
- A body that throws rolls everything back and fails the attempt, and the job's retry runs the body again. `MaxAttempts = 3` on `[Job("pick-order")]` is what gives this job its retries.
- A job enqueued with `step.Transaction` exists only if the step commits, and a worker is woken for it once the step has.
- The job's context is closed inside the body: a wait, a variable, a note, a child, a lock or another step there throws before it writes anything. Make those calls before or after the step. `ctx.JobRef`, `ctx.ExecutionNumber` and `ctx.CancellationToken` stay readable.
- The transaction covers the database Acta uses and nothing else, and the body can run more than once. A call to a provider goes before the first read of `step.Transaction` and carries `step.IdempotencyKey`, as in [charge a card once with the step's idempotency key](../225-step-idempotency-key/).
- Keep the part after the first read short. The open transaction holds its locks until the commit, and on SQLite it holds the database's one write lock, so every other write to that database waits for it.
- The tables have to live in the database Acta uses. A write to another database takes an ordinary step and a row that keeps `step.IdempotencyKey` in a unique column.
- When the commit itself throws, the attempt cannot tell whether it landed: `RunDbStepAsync` throws `OutcomeUnknownException` and the attempt ends. The next attempt reads the step's record, and runs the body only when there is none.
- With `Acta.EntityFrameworkCore` the step hands out your DbContext on its transaction: [save through your DbContext in a database step](../228-database-step-ef-core/).
- `"take-from-shelf"` names the step's record. Rename it and the step is a new one, whose body runs again in a job that had finished the old one.
- The names in `[Job("pick-order")]` and `[Job("print-label")]` and the namespace in `[assembly: JobNamespace("database-step")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PickOrder` and `PrintLabel` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `pick-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The first attempt's body takes three tubs off a shelf of ten, enqueues a label job, and then throws. What does the second attempt find?**

- Seven tubs and one label job
- Ten tubs and no label job
- Seven tubs and no label job

<details><summary>Answer</summary>

Ten tubs and no label job. The body wrote both on the step's transaction, which Acta commits only when the body returns, so the throw rolled both back with it.

</details>

**The second attempt throws after the step. Why does the third attempt take no more tubs?**

- The shelf's table refuses a second update
- The step's record committed with the tubs, so the step answers its stored result and the body does not run
- The job's retry skips every step

<details><summary>Answer</summary>

The step's record committed with the tubs, so the step answers its stored result and the body does not run. The record and the write are one commit: an attempt finds both and replays the step, or finds neither and runs the body.

</details>

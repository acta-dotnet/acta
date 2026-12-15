# How to save an entity and start its job in one EF Core save

## Remember

- Add `.UseActa()` to the context's options where the context is registered, in the container that holds `AddActa`. `db.Enqueue` on a context without it throws at the call and names the line to add.
- Save with `SaveChangesAsync`. The synchronous `SaveChanges` refuses a context with staged jobs and writes nothing.
- When the input already has every value it needs, pass it directly (`db.Enqueue(new FreezeGelato(batchId))`). A job that needs a key the database generates takes the entity form, `db.Enqueue(batch, b => ...)`: the batch object holds its generated id only once the save has committed. Loaded navigation references are copied onto `b`, though a related entity inserted in the same save gets its own generated key only after the commit (read `b.FlavorId` rather than `b.Flavor.Id`).
- `Receipt` and `Ref` are null until a save has written the job. Inside a transaction you opened on the context, the job and both properties are provisional until you commit, and the save joins that transaction instead of opening its own.
- A failed or cancelled save keeps its staged jobs, as EF Core keeps the entities it could not save, so saving again writes both. Disposing the context drops them.
- Under `UseActa()`, the batch's table has to live in the database Acta uses. When your data lives in another database, register the context with `.UseActaOutbox()` instead: the same `db.Enqueue(...)` and `SaveChangesAsync` write an outbox row for a relay to carry, as in [start a job from a transaction in another database](../../700-topology-and-deployment/708-external-outbox/).
- Under a retrying execution strategy a commit that landed and still reported a failure is saved again, the batch and the job alike. A job that must not be enqueued twice takes an idempotency key, as in [keep a repeated request from creating a second job](../010-idempotency-key/).
- In a handler, give each step a context of its own from `IDbContextFactory<T>`: a context shared across steps saves a failed step's rows and staged jobs with the next step's save.
- On SQLite the save holds the database's one write lock until it commits, so code that runs inside the save calls nothing in Acta outside it.
- The name in `[Job("freeze-gelato")]` and the namespace in `[assembly: JobNamespace("enqueue-with-ef-core")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FreezeGelato` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `freeze-gelato-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The save of the duplicate gelato batch throws. What happened to the job staged beside it?**

- It was enqueued, and fails when it finds no batch
- It was never written, and it stays staged on the context
- It runs once any other context saves

<details><summary>Answer</summary>

It was never written, and it stays staged on the context. The job is written in the transaction that saves the batch, so the rollback leaves neither. A failed save keeps its staged jobs, as EF Core keeps the batch it could not save, so a corrected save writes both, and disposing the context drops them.

</details>

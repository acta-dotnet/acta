# How to save through your DbContext on a step's transaction

## Remember

- Ask for `await step.GetDbContextAsync<ShopDb>()` before any other database call on the step. A long outside call above that line holds no connection. The first context opens its own connection, including any Npgsql enum or NodaTime mappings. Asking for the first context after a number, enqueue, connection or transaction throws.
- Register `ShopDb` with `.UseActa()` beside `AddActa` using `AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`. Acta compares the data source and database name in the context's and ledger's connection strings. The step creates a fresh instance outside the DbContext pool, with retries left to the job.
- A second request for the same type returns that instance. A different type joins the same transaction, as do `step.NextSequenceAsync` and `step.EnqueueAsync`. Plain commands can use `await step.GetDbConnectionAsync()` and `await step.GetDbTransactionAsync()` after the context.
- Stage a job with `db.Enqueue` and call `await db.SaveChangesAsync(ct)` before returning. Synchronous `db.SaveChanges()` works without staged jobs. The order, the staged job and the step record commit together.
- Unsaved changes or staged jobs fail the step with `StepFailedException`. Leave `acceptAllChangesOnSuccess` set to true. If you catch a failed or cancelled save and return with nothing left unsaved, earlier writes commit.
- Run saves and commands one at a time and leave the context on its transaction. Return a finished value, materializing any query before you return. Acta disposes the context after the step, so omit `using` on it.
- From the first database ask, a save, `Enqueue`, `ExecuteUpdateAsync`, `ExecuteDeleteAsync` or `ExecuteSqlAsync` on another `UseActa()` context throws. Reads are allowed, including SQL whose side effects Acta cannot detect. A job staged on a `UseActaOutbox()` context is also refused after the first ask because another database stores it.
- Call `ctx` before the first database ask or after the step. From that ask, do only database work and keep the [transaction](../227-database-step/) short. Earlier writes made apart from the step stand even on rollback.
- `"save-order"` names the step's record. Rename it and the step is a new one, whose body runs again in a job that had finished the old one.
- The names in `[Job("place-order")]` and `[Job("send-invoice")]` and the namespace in `[assembly: JobNamespace("database-step-ef-core")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PlaceOrder` and `SendInvoice` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `place-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**Is the order stored if the body throws after `SaveChangesAsync`?**

- Yes, since `SaveChangesAsync` returned
- No, since the save wrote on the step's transaction, which rolled back
- Yes, and the retry saves a second one

<details><summary>Answer</summary>

No, since the save wrote on the step's transaction, which rolled back. The save writes the order and the staged job. Acta commits both with the step's record after the body returns.

</details>

**What happens if the body adds an order to the step's context and returns without saving?**

- The step saves the order itself
- The order is dropped and the step succeeds
- The step fails with `StepFailedException`

<details><summary>Answer</summary>

The step fails with `StepFailedException`. A step that committed with changes left unsaved would record work it did not store, so the body saves with `SaveChangesAsync()` before it returns.

</details>

# How to save through your DbContext in a database step

## Remember

- `step.Db<ShopDb>()` makes a context for this run of the body from the options `ShopDb` is registered with, on the step's transaction. A second call in the body answers the same context.
- Register the context with `.UseActa()`, in the container that holds `AddActa`, by `AddDbContext`, `AddDbContextPool` or `AddDbContextFactory`. The step never rents from a pool, and its context does not retry on its own: the job's retry runs the step again.
- The context is for the database Acta uses. `step.Db<ShopDb>()` compares the server and the database of the context's connection string with Acta's, and refuses a context that names another: write both the same in the two strings.
- The body saves with `SaveChangesAsync()` before it returns. A body that returns with unsaved changes or staged jobs fails the step with `StepFailedException`, and `SaveChangesAsync(false)` is refused.
- Let a save that fails leave the body: the attempt fails, and the retry runs the step again. A body that catches the exception and returns fails the attempt too, because the transaction may hold part of the save.
- Only the contexts the step hands out save inside the body. A save there on another context registered with `UseActa()`, the handler's injected one among them, throws: it would commit outside the step's transaction.
- The step disposes its contexts. Do not wrap one in `using`, and do not use one after the body has returned.
- A context of another type asked for in the same body joins the step's transaction, and so does one asked for after `step.Transaction`, so EF Core and plain commands can share a step.
- A job staged with `db.Enqueue` commits with the step, and a worker is woken for it once the step has. A child of the running job is enqueued after the step, with `ctx.EnqueueChildAsync`.
- The rules of every database step hold here too, the closed context and the short transaction among them: [save your own rows and a step in one transaction](../227-database-step/).
- `"save-order"` names the step's record. Rename it and the step is a new one, whose body runs again in a job that had finished the old one.
- The names in `[Job("place-order")]` and `[Job("send-invoice")]` and the namespace in `[assembly: JobNamespace("database-step-ef-core")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PlaceOrder` and `SendInvoice` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `place-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The first attempt's body saves its order with `SaveChangesAsync` and then throws. Is the order stored?**

- Yes, since `SaveChangesAsync` returned
- No, since the save wrote on the step's transaction, which rolled back
- Yes, and the retry saves a second one

<details><summary>Answer</summary>

No, since the save wrote on the step's transaction, which rolled back. Inside a database step a save does not commit: Acta commits once the body has returned, the order, the staged job and the step's record together.

</details>

**A body adds an order to the step's context and returns without saving. What happens?**

- The step saves the order itself
- The order is dropped and the step succeeds
- The step fails with `StepFailedException`

<details><summary>Answer</summary>

The step fails with `StepFailedException`. A step that committed with changes left unsaved would record work it did not store, so the body saves with `SaveChangesAsync()` before it returns.

</details>

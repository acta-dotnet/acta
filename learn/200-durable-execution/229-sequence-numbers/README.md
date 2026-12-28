# How to number invoices without a gap

## Remember

- The first take of a name answers 1, and each later one the next number. A sequence needs no declaration: it exists from its first take.
- A series you already have goes on from its last number: `await jobs.Sequences.EnsureAsync(name, atLeast: 104283)` makes the next take answer 104284. It never lowers a sequence, so the line can run every time the application starts.
- Take the number in the transaction that stores its row, `step.NextSequenceAsync(name)` in a database step or `jobs.Sequences.NextAsync(transaction, name)` on a transaction of your own. The number is then stored with the row or given back.
- In a handler, take the number inside `ctx.RunDbStepAsync` and return it from the body. A take in a bare line runs again on every entry and takes another number.
- A number is final at the commit. One taken in a transaction that rolls back is given out again, so print it or send it after the commit.
- After a failure, roll the whole transaction back. A rollback to a savepoint set after the take keeps the number, and a commit then leaves a gap.
- Every other take of the same name waits until the transaction ends. Take the number late, keep what follows it short, and take several sequences in one order.
- `jobs.Sequences.NextAsync(name)` with no transaction commits the number at once: unique and rising, with a gap where it goes unused.
- A sequence is named as a lane is, in up to 64 characters, and belongs to the database Acta uses and not to a namespace. A year or a shop with a series of its own goes into the name: `$"invoice.{year}"`.
- The sequence and the table have to live in the same database. A row in another database cannot be stored in one transaction with its number.
- With `Acta.EntityFrameworkCore`, `db.NextSequenceAsync(name)` takes the number on the context's open transaction: [save through your DbContext in a database step](../228-database-step-ef-core/).
- `CreateInvoice` is stored with each job as its input, and `"number-invoice"` names the step's record. Treat both as permanent once jobs exist: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The first attempt takes number 1, stores the invoice, and then throws. Which number does the second attempt get?**

- Number 1
- Number 2
- Number 1 or 2, by chance

<details><summary>Answer</summary>

Number 1. The step took it on the step's transaction, and the throw rolled that transaction back, so the number was never given out. Had another transaction taken number 1 between the two attempts, the second attempt would get number 2, and the series would still have no gap.

</details>

**A handler calls `jobs.Sequences.NextAsync("invoice")` in a bare line and then waits for a signal. What happens when the signal arrives?**

- The handler goes on with the number it took
- The handler runs from the top and takes another number
- The take is refused

<details><summary>Answer</summary>

The handler runs from the top and takes another number. Only a step's result is recorded, so a number the handler has to keep is taken in a database step and returned from its body.

</details>

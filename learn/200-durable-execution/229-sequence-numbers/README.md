# How to number invoices without a gap

## Remember

- The first take of a name answers 1, and each later one the next number. A sequence needs no declaration: it exists from its first take.
- Run `await jobs.Sequences.EnsureAsync(name, atLeast: 104283)` outside the step to set a floor. The next number is 104284 if the counter was no higher and nobody else took a number first. Acta refuses `EnsureAsync`, `GetCurrentAsync` and `ListAsync` from the first database ask on the step.
- Take the number in the transaction that stores its row, with `await step.NextSequenceAsync(name)` in a step or `await jobs.Sequences.NextAsync(transaction, name)` on a transaction of your own. Commit only when the row carries the number. A committed number you leave unused makes a gap.
- In a handler, take the number inside `ctx.RunStepAsync` and return it from the body. A take in a bare line runs again on every entry and takes another number.
- A number is final at the commit. One taken in a transaction that rolls back is given out again, so print it or send it after the commit.
- Let errors leave the body to roll back the whole transaction. If you catch an error and return, the number stays taken. A rollback to a savepoint set after the take keeps the number, and a commit then leaves a gap.
- Every other take of the same name waits until the transaction ends. Take the number late, keep what follows it short, and take several sequences in one order.
- `jobs.Sequences.NextAsync(name)` with no transaction commits the number at once: unique and rising, with a gap where it goes unused.
- A sequence is named as a lane is, in up to 64 characters, and belongs to the database Acta uses and not to a namespace. A year or a shop with a series of its own goes into the name: `$"invoice.{year}"`.
- The sequence and the table have to live in the same database. A row in another database cannot be stored in one transaction with its number.
- With EF Core ask for the [step's context](../228-database-step-ef-core/) before taking the number. Both `await step.NextSequenceAsync(name)` and `await db.NextSequenceAsync(name, ct)` then use the context's transaction.
- `CreateInvoice` is stored with each job as its input, and `"number-invoice"` names the step's record. Treat both as permanent once jobs exist: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**If the first attempt throws after writing invoice 1 and nobody else takes a number, which number does the retry get?**

- Number 1
- Number 2
- Number 1 or 2, by chance

<details><summary>Answer</summary>

Number 1. The step took it on the step's transaction, and the throw rolled that transaction back, so the number was never given out. Had another transaction taken number 1 between the two attempts, the second attempt would get number 2, and the series would still have no gap.

</details>

**What happens on resumption if the handler called `jobs.Sequences.NextAsync("invoice")` outside a step before waiting for a signal?**

- The handler goes on with the number it took
- The handler runs from the top and takes another number
- The take is refused

<details><summary>Answer</summary>

The handler runs from the top and takes another number. Take the number on the step's transaction and return it from the body. A replay then returns that number without taking another.

</details>

# How to charge a card once with the step's idempotency key

## Remember

- `step.IdempotencyKey` never changes. It is made from the job and the step's name alone, so it is the same after a retry, a crash, a reclaim, a restart, a later firing of a permanent job, and `ResetStateAsync`.
- A provider keeps a result under its key, Stripe for at least 24 hours and failures included. A declined card stays declined under its key, so charging again takes a new step or a new job, not a retry.
- A provider that keeps no keys and can be searched takes the key as a reference of the charge: the body looks the charge up by `step.IdempotencyKey` first and charges only when it finds none.
- A provider refuses other parameters under a key it holds. Build the call from the job's input, never from the clock or a fresh read.
- A key from the business operation stays the stronger choice where one exists: two jobs for one order have two step keys. This program enqueues the order's job under the order's idempotency key, so one order is one job.
- A step that is meant to charge again takes a name of its own. A permanent job that resets its state and keeps one step name sends the same key at every firing, and a provider that still holds the key answers with the first charge. Name such a step by its firing, `$"charge.f{ctx.FiringId:N}"`, or make the charge per period a `PerOccurrence` job, as here.
- The step's own database write is safe to repeat when its row keeps `step.IdempotencyKey` in a unique column. A write that cannot be repeated by itself, such as adding to a balance, commits with an insert into a table of applied keys. In the database Acta uses it needs neither: [save your own rows and a step in one transaction](../227-database-step/).
- `step.IdempotencyKeyFor("refund")` gives each of several effects in one body a key of its own.
- The key is made from the step's name, so `"charge-card"`, `"record-payment"` and `"charge-fee"` are part of it. Rename `"charge-card"` and the step is a new one with a new key: the provider charges again.
- The names in `[Job("charge-order")]` and `[Job("charge-monthly-fee")]` and the namespace in `[assembly: JobNamespace("step-idempotency-key")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ChargeOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).
- With Stripe the charge step's body is `new PaymentIntentService().CreateAsync(options, new RequestOptions { IdempotencyKey = step.IdempotencyKey }, ct)`, with `options` built from the job's input. The stand-in here keeps Stripe's rules, so the program runs with nothing installed.

## Check yourself

**The first run dies after the provider took the charge and before Acta recorded the step. What does the retry send?**

- A new key, since the retry is a later execution
- The key the first run sent, and the provider answers with the charge it kept
- Nothing, since the step is skipped

<details><summary>Answer</summary>

The key the first run sent, and the provider answers with the charge it kept. The key is made from the job's UUID and the step's name, and a retry changes neither.

</details>

**Two jobs are enqueued for one order, and each charges in a step named `"charge-card"`. How many charges can the provider take?**

- One, since the steps share a name
- Two, since each job has its own ref and so each step has its own key
- None, since the provider refuses the second key

<details><summary>Answer</summary>

Two, since each job has its own ref and so each step has its own key. Enqueue the order's job under the order's idempotency key, as this program does, or charge under a key of the order's own.

</details>

# How to run a job for past periods

## Remember

- Acta has no backfill call of its own. A backfill is ordinary jobs, one for each period, with the period in the input.
- The idempotency key names the period, here the store and the day, and nothing about who asked. A second request for the same period answers the first job instead of making another.
- Make the key the way the everyday enqueue makes it. `IdempotencyKey.PerDay("reconcile-day", store, day)` is the key `PerDay("reconcile-day", store)` makes on that day, so a backfill does not repeat a day the daily enqueue already did.
- The correlation key names the request. It is how someone finds every job of one backfill later, on the dashboard or with `ListAsync`.
- A schedule that runs the same work every night keeps its own times while a backfill runs. Neither waits for the other, so decide whether the nightly run should stay on.
- Before a large backfill, try a small range first, and check that finished jobs are kept long enough for the audit you will need.
- The name in `[Job("reconcile-day")]` and the namespace in `[assembly: JobNamespace("backfill-past-periods")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ReconcileDay` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `reconcile-day-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**Two operators each ask for the same week to be backfilled, a day apart. How many jobs reconcile each day?**

- Two: each request makes its own
- One: the second request answers the first one's jobs
- None: the second request cancels the first

<details><summary>Answer</summary>

One: the second request answers the first one's jobs. The key names the store and the day, not the request, so both requests name the same job.

</details>

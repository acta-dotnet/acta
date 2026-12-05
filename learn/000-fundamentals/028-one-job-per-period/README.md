# How to allow one job per hour or per day

## Remember

- The period is part of the key, so it is counted the same way by every caller: in UTC. A day that should end at local midnight takes the `PerDay` overload with a `DateOnly` you work out yourself.
- The key lets one job in per period. It does not spread jobs out: a job at 10:59 and another at 11:00 are both let in. To pace work, see [Keep calls to a partner API under its quota](../../200-durable-execution/226-partner-api-quota/).
- The second enqueue of a period answers the first job, whatever became of it. A job that failed is not run again by another enqueue in the same period.
- The key carries the job's name, so two jobs can use the same business key for the same hour without meeting.
- A key holds for as long as its job is kept. Retention deletes the job and frees the key.
- The name in `[Job("send-summary")]` and the namespace in `[assembly: JobNamespace("one-job-per-period")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendSummary` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-summary-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**A job is enqueued at 10:59 UTC and again at 11:01 UTC, both under `IdempotencyKey.PerHour`. How many jobs are there?**

- One: the two are two minutes apart
- Two: they fall in different hours
- None: the second cancels the first

<details><summary>Answer</summary>

Two: they fall in different hours. The key carries the hour, not the time since the last job.

</details>

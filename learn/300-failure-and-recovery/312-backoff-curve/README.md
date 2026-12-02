# How to set how long a job waits between retries

## Remember

- With no `Backoff`, retries back off from a minute to a day over 15 attempts, about 4.4 days in all.
- Between two attempts a job waits in the database under its name. The name in `[Job("flaky-transfer")]` and the namespace in `[assembly: JobNamespace("backoff-curve")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FlakyTransfer` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `flaky-transfer-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

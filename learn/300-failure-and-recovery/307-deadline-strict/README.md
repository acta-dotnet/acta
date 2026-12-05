# How to drop a job that is past its deadline

## Remember

- Under a strict deadline a failure whose retry would land past the deadline ends the job. `ctx.IsLastAttempt` answers for the moment it is read, and the completion reads the time left again when it lands, so close to the deadline the answer can change in between.
- The name in `[Job("generate-report")]` and the namespace in `[assembly: JobNamespace("deadline-strict")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GenerateReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `generate-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

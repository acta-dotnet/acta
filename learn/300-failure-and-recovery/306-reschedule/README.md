# How to check again later without spending a retry

## Remember

- `RescheduleAsync` ends the attempt by throwing, so a broad `catch` around it swallows the reschedule. Catch narrower, or rethrow `JobControlException`; the build flags the broad catch as `ACTA0151`.
- Between two attempts a job waits in the database under its name. The name in `[Job("poll-resource")]` and the namespace in `[assembly: JobNamespace("reschedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PollResource` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `poll-resource-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

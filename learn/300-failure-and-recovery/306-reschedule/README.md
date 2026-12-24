# How to check again later without spending a retry

## Remember

- `RescheduleAsync` ends the attempt by throwing, so a broad `catch` around it swallows the reschedule. Catch narrower, or rethrow `JobControlException`; the build flags the broad catch as `ACTA0151`.
- `ctx.ExecutionNumber` counts every claim of the job, so a retry, a resume after a wait, and an execution that a full concurrency key or a rate limit turned away move the job along the curve too. A job that does more than poll can start later on the curve.
- A permanent job's number never goes back to one. There the handler counts the polls of each firing in a variable, and `ctx.FailAsync` would stop the job for good: [Polling until something is ready](../../../docs/developer-guide.md#polling-until-something-is-ready).
- A reschedule spends no retry, so `MaxAttempts` never ends a job that only polls. Give it a `Deadline`, or call `ctx.FailAsync` past a number of polls.
- Between two attempts a job waits in the database under its name. The name in `[Job("poll-resource")]` and the namespace in `[assembly: JobNamespace("reschedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PollResource` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `poll-resource-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

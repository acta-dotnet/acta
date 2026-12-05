# How to cut off an attempt that runs too long

## Remember

- A handler that ignores its token cannot be stopped from outside: it keeps its lease and its locks until it returns. Pass the token to everything the handler awaits.
- The name in `[Job("slow-report")]` and the namespace in `[assembly: JobNamespace("execution-timeout")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

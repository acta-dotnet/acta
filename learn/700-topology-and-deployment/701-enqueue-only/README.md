# How to enqueue from a process that runs no worker

## Remember

- `AddWorker<TManifest>()` is what makes a process run handlers. Without it the host is enqueue-only, and it registers nothing: a generated call carries its namespace and job name.
- The name in `[Job("welcome-user")]` and the namespace in `[assembly: JobNamespace("enqueue-only")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `WelcomeUser` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `welcome-user-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

# How to use your own services in a handler

## Remember

- An instance handler is resolved through the app's container, so constructor injection is the whole mechanism and no marker interface is needed. A static method suits a handler that needs no service.
- The name in `[Job("send-welcome-email")]` and the namespace in `[assembly: JobNamespace("dependency-injection")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendWelcomeEmail` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-welcome-email-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

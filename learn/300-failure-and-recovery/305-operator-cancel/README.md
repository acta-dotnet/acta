# How to cancel a running job from outside

## Remember

- A cancel ends the job where it stands and gives its handler no later turn. Work that must follow a cancel, such as a compensation, is started by the code that cancels. Cancelling a parent cancels its unfinished children too.
- An operator can pause, resume or restart a job long after it was enqueued, and the job asks for its handler by name. The name in `[Job("big-export")]` and the namespace in `[assembly: JobNamespace("operator-cancel")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `BigExport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `big-export-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

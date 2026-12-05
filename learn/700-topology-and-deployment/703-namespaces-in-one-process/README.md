# How to run two namespaces in one process

## Remember

- A worker claims only the jobs of its own namespace. One `AddWorker` owns one namespace, and a namespace's name is permanent: jobs, schedules and keys are stored under it and there is no rename.
- The names in `[Job("process-order")]` and `[Job("charge-payment")]` and the namespaces `"orders"` and `"payments"` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

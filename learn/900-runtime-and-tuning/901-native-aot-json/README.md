# How to give Acta a JSON context for Native AOT

## Remember

- A host that starts without reflection checks every job's JSON input and result type and refuses to start, naming each one the context lacks. Set `UseStringEnumConverter = true` and camelCase naming on the context, the form a JIT host writes.
- The name in `[Job("process-order")]` and the namespace in `[assembly: JobNamespace("native-aot-json")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

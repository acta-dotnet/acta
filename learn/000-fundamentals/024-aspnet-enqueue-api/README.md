# How to start a job from an HTTP endpoint and poll it

## Remember

- The POST answers as soon as the job is stored, and the work happens after the response. A request that waits for the work instead is a wait with a time limit: [Read the outcome of a wait that can time out](../../300-failure-and-recovery/311-call-outcome-timeout/).
- A client that repeats the POST, after a timeout of its own, starts a second job. Give the enqueue a key made from the request: [Keep a repeated request from creating a second job](../010-idempotency-key/).
- The ref in the address is the job's public identity. `JobRef` binds from the route, so a malformed ref answers 400 and a ref that names no job answers 404.
- To find the jobs of one request or one customer later, add a correlation key or tags to the enqueue: [Carry a correlation key from parent to child](../../400-observability-and-alerts/408-correlation-id/), [Label jobs so you can find them](../018-tags/).
- The name in `[Job("import-csv")]` and the namespace in `[assembly: JobNamespace("aspnet-enqueue-api")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ImportCsv` is stored with each job as its input, and `ImportResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `import-csv-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

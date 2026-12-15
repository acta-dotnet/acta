# How to stop cleanly when a job is cancelled

## Remember

- The token belongs to one attempt. It is cancelled by a cancel from outside, by the execution timeout, by a worker that is shutting down, and when the worker has lost its lease on the job.
- What comes next depends on the cause, and Acta decides it: a cancel ends the job as Cancelled, an execution timeout retries the job or fails it as its retry settings say, and a shutdown or a lost lease leaves the job for another attempt.
- A cancel from outside ends the job at once. The worker that runs it cancels the token at its next heartbeat, 45 seconds apart unless `Advanced.HeartbeatInterval` says otherwise; this program sets one second so its run is short.
- Nothing stops a handler that ignores its token: it runs on until it returns. Past its execution timeout it keeps its lease and its locks until then.
- No call on `ctx` takes a token: each is cancelled with the attempt.
- The name in `[Job("slow-import")]` and the namespace in `[assembly: JobNamespace("cancellation-token")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowImport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-import-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

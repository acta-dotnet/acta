# How to escalate an alert as failures add up

## Remember

- An automatic alert is an incident: one open alert for a job, a kind and a reason. A repeat folds into it and raises its occurrence count, the job's next success resolves it, and a later failure opens a new one.
- The name in `[Job("unstable-report")]` and the namespace in `[assembly: JobNamespace("alert-escalation")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `UnstableReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `unstable-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

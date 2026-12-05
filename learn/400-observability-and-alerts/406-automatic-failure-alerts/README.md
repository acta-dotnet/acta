# How to get an alert when a job fails

## Remember

- With nothing set, a job alerts on its first failed attempt, again when its failures in a row reach `AlertFailureThreshold`, and when it fails for good. `AlertProfile` on the job changes that, and `None` turns it off for that job.
- Automatic alerts go to the `default` channel unless the job names another with `AlertChannelName`. Until the app configures it, `default` writes to the log.
- The alert is not instant: `sys.alerts` turns failure events into alerts once a minute, so one appears up to about two minutes after the failure.
- The names in `[Job("process-report")]` and `[Job("refresh-cache")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessReport` and `RefreshCache` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

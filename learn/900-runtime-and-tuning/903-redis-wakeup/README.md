# How to wake workers across processes with Redis

## Remember

- Redis wakeup is optional. Polling the database is what makes pickup correct, and a wakeup only makes it sooner. Two Acta databases on one Redis take different `ChannelPrefix` values.
- The name in `[Job("ping")]` and the namespace in `[assembly: JobNamespace("redis-wakeup")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `Ping` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `ping-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

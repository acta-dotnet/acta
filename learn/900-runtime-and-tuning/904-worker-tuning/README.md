# How to set how many jobs a worker runs at once

## Remember

- Each `AddWorker` in a process is a worker of its own with `MaxConcurrentExecutors` executors. Its default is four for each processor, never under 8 or over 64. `SafetyPollInterval` is one second by default and cannot be shorter.
- The name in `[Job("slow-task")]` and the namespace in `[assembly: JobNamespace("worker-tuning")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

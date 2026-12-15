# How to set how many jobs a worker runs at once

## Remember

- Leave `MaxConcurrentExecutors` and `MinConcurrentExecutors` unset unless a worker must not pass a count, as this one must not. Unset, a worker starts with `MinConcurrentExecutors` (`clamp(ProcessorCount * 4, 8, 64)`) executors and doubles them up to `MaxConcurrentExecutors` (`clamp(ProcessorCount * 16, 32, 256)`) while that finishes more work. `MaxConcurrentExecutors` is a ceiling (lowering it below the default start clamps the start down to match); set `MinConcurrentExecutors` and `MaxConcurrentExecutors` to the same value for a fixed pool. Each `AddWorker` in a process is a worker of its own. `Advanced.SafetyPollInterval` is one second by default and at least 100 ms.
- The name in `[Job("slow-task")]` and the namespace in `[assembly: JobNamespace("worker-tuning")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowTask` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-task-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

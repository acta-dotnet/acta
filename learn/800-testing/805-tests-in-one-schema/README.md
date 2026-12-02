# How to run every test class in one schema

## Remember

- The project still declares its namespace once, in `[assembly: JobNamespace("one-schema")]`. A host with no override, such as the application's own, stores its jobs under that name and the name in `[Job("echo")]`. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- The override is per host. `j.OverrideNamespace<OneSchemaJobs>(Namespace)` runs that host's worker under the new name, and the host's generated calls and inputs enqueue there.
- Without the override, hosts on one schema share one namespace, and a test that runs the next job of that namespace can run a job another class enqueued.
- `Echo` is stored with each job as its input, and `EchoResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `echo-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

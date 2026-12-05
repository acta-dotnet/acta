# How to keep several jobs in one class

## Remember

- `[Job]` goes on a method, and the method owns the job's identity. The class is there for organization and for the services its constructor takes.
- The names in `[Job("shout")]`, `[Job("double-it")]` and `[Job("halve")]`, and the namespace in `[assembly: JobNamespace("many-jobs-one-class")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

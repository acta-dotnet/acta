# How to write a job that takes no input

## Remember

- A job with no input stores no payload: nothing is serialized. It is the common form for a recurring or scheduled job.
- The name in `[Job("heartbeat")]` and the namespace in `[assembly: JobNamespace("no-input-job")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

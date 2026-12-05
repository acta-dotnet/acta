# How to pause and resume a schedule

## Remember

- When a paused schedule resumes, its `MisfireStrategy` decides what becomes of the occurrences that passed meanwhile, as it does after downtime.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("hourly-report")]` and the namespace in `[assembly: JobNamespace("schedule-control")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

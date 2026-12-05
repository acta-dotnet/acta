# How to replace a timer loop with an interval schedule

## Remember

- An interval steps on the grid of its anchor, the deploy that introduced it, and never drifts. A duration's largest unit is the day: write a month or a year as a cron.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("heartbeat")]` and the namespace in `[assembly: JobNamespace("interval-schedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

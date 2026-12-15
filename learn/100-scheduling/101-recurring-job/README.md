# How to run a job on a repeating schedule

## Remember

- A schedule is written by a deploy: `jobs migrate` or `jobs deploy` in production, the development start on your own machine.
- By default (`PerOccurrence`), every firing is its own root job with its own steps, retries, result, and retention. Declare `ScheduledDelivery = ScheduledDelivery.Permanent` when a job should share one permanent row and cursor across firings ([keep a system in sync](../109-continuous-synchronization/), [start each firing clean](../../200-durable-execution/214-reset-state/)).
- The handler does its bounded work and returns. Never loop inside it: the schedule brings the next firing.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("purge-stale-sessions")]` and the namespace in `[assembly: JobNamespace("recurring-job")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

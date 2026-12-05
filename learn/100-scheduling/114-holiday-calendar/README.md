# How to skip public holidays on a daily schedule

## Remember

- A `daily-local-time` calendar fires at its `times` on its `days`, every day when none are given, minus its `excludedDates`.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("daily-report")]` and the namespace in `[assembly: JobNamespace("reports")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

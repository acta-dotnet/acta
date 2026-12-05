# How to run a job on the last business day of each month

## Remember

- Business days are Monday to Friday unless the definition's `businessDays` says otherwise, minus its `holidays`. A local time in a daylight-saving gap resolves to the instant time resumes, and an ambiguous one to its earlier instant.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("settle")]` and the namespace in `[assembly: JobNamespace("settlement")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

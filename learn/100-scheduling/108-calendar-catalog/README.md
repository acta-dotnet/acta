# How to drive a schedule from a published calendar

## Remember

- Workers never publish a calendar. A deploy step saves the draft, previews it and publishes it before the deploy of the jobs that name it, and a deploy that finds a calendar unpublished fails and writes nothing. Saving a definition the latest version already holds writes nothing, so the step runs again as it is.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("tick")]` and the namespace in `[assembly: JobNamespace("calendar-catalog")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

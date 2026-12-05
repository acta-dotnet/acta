# How to keep a schedule inside office hours

## Remember

- An occurrence outside every window is omitted, never moved to the next opening. A window includes its start and not its end, so a firing exactly at the opening counts and one exactly at the close does not.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("sync-crm")]` and the namespace in `[assembly: JobNamespace("crm")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

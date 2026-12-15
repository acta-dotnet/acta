# How to keep a schedule inside office hours

## Remember

- **Try it in the dashboard.** After running this example, start the [dashboard sample](../../000-fundamentals/022-dashboard/) with `Acta__Dashboard__EnableControls=true`. Both use the same SQLite file by default. Open **Calendars**, select the shared `office-hours` calendar and choose **Start a draft from this version**.
- **Close early on Fridays.** In **Week**, change the end of Friday's afternoon window from 17:00 to 16:00. For a single Friday, use **Date overrides** instead. Save the draft and check **Forecast** and **Bound schedules**. Choose **Publish version**, enter a reason and confirm.
- An occurrence outside every window is omitted, never moved to the next opening. A window includes its start and not its end, so a firing exactly at the opening counts and one exactly at the close does not.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("sync-crm")]` and the namespace in `[assembly: JobNamespace("crm")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

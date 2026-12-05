# How to page the on-call from a job, and stand the page down

## Remember

- The key names the incident. While an alert with that key is open in the namespace, raising it again adds to that alert and raises its count; once it is resolved, the next raise opens a new one.
- `ctx.ResolveAlertAsync(key)` resolves the open alert with that key, whichever job raised it, and answers whether one was open. A watch can call it every time it finds the backlog short.
- Acknowledging says someone is on it and leaves the alert open; resolving closes it. Neither changes a job.
- An alert a handler raises is delivered once. Acta sends reminders only for the alerts it raises itself, about a job that keeps failing, because it cannot know whether a handler's statement still holds.
- `AlertAsync` and `ResolveAlertAsync` are bare lines here, so they run again each time the handler is entered again. In a handler that retries, sleeps or waits, put each in a step: a raise that runs twice counts twice, and one that runs again after the resolve opens a new alert.
- The row is written at once; delivery to the channel runs on the `sys.alerts` pass, within about a minute. With no channel named, the alert goes to the `default` channel, which writes to the log: [Route alerts to Slack from configuration](../405-real-alert-routing/).
- The name in `[Job("watch-backlog")]` and the namespace in `[assembly: JobNamespace("page-on-call")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `CheckBacklog` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `watch-backlog-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The watch sees the long backlog five times before anyone resolves the alert. How many alerts are open?**

- Five, one for each time
- One, counted five times
- None: only the first raise is kept

<details><summary>Answer</summary>

One, counted five times. Every raise under a key that is already open adds to the open alert.

</details>

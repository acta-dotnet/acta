# How to start work when the app starts

## Remember

- Every instance of the app runs the startup line, and so does every restart. Without a key, each one makes a job of its own.
- `IdempotencyKey.PerDay` puts the day, counted in UTC, into the key: one job a day, however often the app starts. `PerHour` does the same for an hour. A key with no period in it holds for as long as its job is kept.
- A start that finds the day's job gets that job back, whatever state it is in. A job that failed this morning is not run again by a restart this afternoon; restart the job itself.
- Register the hosted service after `UseActa`. Hosted services start in the order they were registered, and the one `UseActa` registers checks the database first, and creates its tables where `MigrateOnStartup` is set.
- A `jobs` command, such as `jobs migrate`, exits before a hosted service registered after `UseActa` starts, so it enqueues nothing.
- Run this program a second time on the same day and both of its starts answer `Deduplicated`: the day's job is already there.
- The job takes no input, so the enqueue names it by the call the manifest generates: `StartWorkAtStartupJobs.ImportCatalogue()`.
- The name in `[Job("import-catalogue")]` and the namespace in `[assembly: JobNamespace("start-work-at-startup")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

**Ten instances of an app start within the same second, each enqueuing the import under the same `PerDay` key. How many import jobs are there?**

- Ten: one for each instance
- One: every instance after the first gets the first one's job back
- None: the instances refuse each other

<details><summary>Answer</summary>

One: every instance after the first gets the first one's job back. The key, not the caller, decides which job an enqueue names.

</details>

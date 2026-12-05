# How to run a scheduled job now, and see when it runs next

## Remember

- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("close-books")]` and the namespace in `[assembly: JobNamespace("run-schedule-now")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- A trigger is one extra firing. It leaves the schedule's own times untouched, so the next occurrence still fires when it would have.
- A trigger is refused while the schedule is paused, while its namespace is suspended, and while its job is not `Idle`: paused, cancelled, failed, or still running an earlier firing. On a `PerOccurrence` job it is refused while the schedule is at `MaxOutstanding`. Read `Action` on the answer.
- A trigger fires now, not for a past occurrence. The firing carries no period of its own unless the job's input or the application's data gives it one.
- A scheduled job goes back to `Idle` after each firing and never finishes, so `WaitAsync` on the job a trigger answers waits out its whole time limit. A job declared `ScheduledDelivery = PerOccurrence` is a fresh job for each firing, and that one can be waited for.
- `PreviewAsync` answers in UTC, counted from now, and changes nothing.

## Check yourself

**The monthly schedule is due on the 1st at 02:00. An operator triggers it on the 28th at 23:10. When does the job run?**

- On the 28th only: the trigger takes the place of the next occurrence
- On the 28th at 23:10 and again on the 1st at 02:00
- On the 1st only: a trigger waits for the next occurrence

<details><summary>Answer</summary>

On the 28th at 23:10 and again on the 1st at 02:00. A trigger is one extra firing and leaves the schedule's own times untouched.

</details>

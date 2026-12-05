# How to test a job that sleeps or waits with a time limit

## Remember

- `"trial-ends"` names the timer the reminder sleeps on, and `"paid"` the signal the order waits for. A test that renames one is testing a different job from the one already stored.
- A job that sleeps or waits can stay stored for days. The names in `[Job("trial-reminder")]` and `[Job("await-payment")]` and the namespace in `[assembly: JobNamespace("testing-sleeps-and-timeouts")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ForceTimerDueAsync` makes a job's sleep due now, and `ForceWaitTimeoutDueAsync` the time limit of its wait. Each takes the job and the name of the timer or the signal.
- Neither runs the job. `RunOnceAsync` drives the next attempt, so the test still decides when the job moves.
- These are calls on the test host. Production code has no way to skip a sleep.

## Check yourself

**A test calls `ForceTimerDueAsync` and then asserts the job's result, with no `RunOnceAsync` between them. What does it see?**

- The result: making the timer due finishes the job
- No result yet: the job is still waiting to be run
- An exception, because the timer was already due

<details><summary>Answer</summary>

No result yet: the job is still waiting to be run. `ForceTimerDueAsync` only moves the timer to now. The job runs when the test drives it with `RunOnceAsync`, and that attempt finds the sleep over.

</details>

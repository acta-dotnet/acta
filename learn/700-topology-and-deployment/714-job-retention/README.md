# How to keep finished jobs for a set time

## Remember

- With nothing set, a finished job is kept 90 days. `JobsOptions.Retention` changes that for the whole app, and `Retention` on a `[Job]` wins over it for that job.
- A job keeps the date it finished with. A changed `Retention`, the app's or a job's, applies to the jobs that finish after the deploy that carries it.
- A job's `Retention` keeps the job. Its events and alerts still go once the app's `Retention` has passed, so a job kept a year under an app `Retention` of 30 days is there with its result and without its event history. A job that goes sooner than the app's `Retention` takes its settled alerts with it, an open incident included: no alert outlives its job.
- Deleting is the work of `sys.retention`, a job Acta runs every hour in each namespace. Nothing is deleted the instant its time is up.
- A job is kept past its date while an alert of its is still undelivered, and a child is kept until its parent has finished and is due as well.
- No call deletes a job sooner. Retention removes Acta's record of finished work and nothing of your own data.
- Applications that deploy the same namespace set the same `JobsOptions.Retention`: the deploy writes it to the definition of each job that states none.
- The names in `[Job("send-newsletter")]` and `[Job("charge-card")]` and the namespace in `[assembly: JobNamespace("job-retention")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendNewsletter` and `ChargeCard` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-card-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**An app keeps finished jobs 90 days. A deploy changes `JobsOptions.Retention` to 30 days. What happens to a job that finished yesterday?**

- It is deleted 30 days after it finished
- It is deleted 90 days after it finished: it keeps the date it finished with
- It is deleted at once, with every job older than 30 days

<details><summary>Answer</summary>

It is deleted 90 days after it finished: it keeps the date it finished with. The new time applies to jobs that finish after the deploy.

</details>

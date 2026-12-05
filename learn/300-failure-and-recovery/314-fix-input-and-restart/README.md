# How to fix a failed job's input and run it again

## Remember

- A restart keeps every step that succeeded. `"render-pdf"` is the key to that step's stored result, so the second run reads the PDF it made and does not render again.
- A kept step returns what it computed from the old input. When the correction changes what a finished step should have produced, restart is the wrong tool: enqueue a new job.
- The input of a job that stored one can be changed in every state but while it is running, because a worker may already have read it. The answer's `Action` says whether the change was applied.
- A restart is the same job: the same ref, the same history with the failure in it, and a fresh budget of attempts.
- `UpdateInputAsync` and `RestartAsync` each take a reason, and each writes an event, so the history says what changed and why. It says who as well when the calls go through `jobs.As("ana")`.
- The name in `[Job("send-invoice")]` and the namespace in `[assembly: JobNamespace("fix-input-and-restart")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendInvoice` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-invoice-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The job rendered its PDF in a step, then failed on a bad address. The address is corrected and the job restarted. How often is the PDF rendered in all?**

- Twice: a restart runs the handler from its first line
- Once: the step that succeeded is not run again
- Never again, and the second run has no PDF

<details><summary>Answer</summary>

Once: the step that succeeded is not run again. The handler does run from its first line, and the step answers from its stored result.

</details>

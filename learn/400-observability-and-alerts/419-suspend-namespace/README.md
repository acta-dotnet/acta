# How to hold new work out of a namespace during an incident

## Remember

- A suspended namespace refuses every new job: the enqueue throws `EnqueueRejectedException` with the reason `NamespaceSuspended`, and nothing is stored.
- The jobs the namespace already holds still run, the ones waiting on a retry too. To stop those, pause or cancel them: [Cancel a running job from outside](../../300-failure-and-recovery/305-operator-cancel/).
- A job that is already running may still start a child in the namespace. Only new work from outside is refused.
- The namespace's schedules are held as well, and a trigger by hand is refused. On the resume, each schedule's `MisfireStrategy` decides what the missed time is worth, as it does after downtime.
- Acta's own jobs in the namespace stop too, so its alerts are not delivered and its old jobs are not deleted until the resume.
- Suspending a suspended namespace changes nothing and writes no event. Each suspend and resume that does change something writes one, with its reason.
- Both calls exist over HTTP as well.
- The name in `[Job("charge-card")]` and the namespace in `[assembly: JobNamespace("suspend-namespace")]` are stored with every job, and the namespace is the name the suspend takes. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ChargeCard` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-card-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**A namespace is suspended while it holds two hundred jobs that are ready to run. What happens to them?**

- They are cancelled
- They wait until the resume
- They still run: a suspend refuses new work only

<details><summary>Answer</summary>

They still run: a suspend refuses new work only. Pause or cancel the jobs themselves to stop them.

</details>

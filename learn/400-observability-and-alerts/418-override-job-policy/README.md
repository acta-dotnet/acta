# How to change a job's retry settings without a deploy

## Remember

- An override can change a job's attempts, backoff, execution timeout, deadline, retention, alert settings, event recording, priority, concurrency limit and rate limit. The same call is on the dashboard and over HTTP.
- The call replaces the whole override set. A field it leaves out is cleared, and an empty set clears them all.
- The definition's version guards the edit: a call that carries an older version than the stored one is refused, so two operators cannot overwrite each other unseen.
- Workers pick the change up on their next heartbeat, 45 seconds by default. This program sets one second so its run is short; every worker of a namespace must use the same `Advanced.HeartbeatInterval`.
- An override changes what happens next. A job that had already failed stays failed until someone restarts it: [Restart a failed job and keep its history](../../300-failure-and-recovery/310-operator-restart/).
- An override of priority or event recording reaches the jobs enqueued after it, since both are copied onto a job when it is enqueued. A permanent job, the one job a schedule fires again and again, takes new event recording at once, and a new priority at once when it is Idle.
- The name in `[Job("sync-inventory")]` and the namespace in `[assembly: JobNamespace("override-job-policy")]` are stored with every job, and they are how the call finds the definition. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SyncInventory` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sync-inventory-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**A job has `MaxAttempts` and `Backoff` overridden. An operator sends `new DefinitionPolicyOverrides(MaxAttempts: 8)`. What is the backoff now?**

- The overridden backoff: the call changed attempts only
- The backoff the code declares: the call replaced the whole set
- None: the job retries at once

<details><summary>Answer</summary>

The backoff the code declares: the call replaced the whole set. A field the call leaves out is cleared.

</details>

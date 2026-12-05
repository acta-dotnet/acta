# How to start a job from a transaction in another database

## Remember

- The outbox table lives in the shop's database, so it comes from the shop's own migrations (`SqliteMigrations.CreateOutboxScript()`) or `ApplyOutboxAsync`; Acta never creates it on its own. A table other than `acta_outbox` must match `source.Table`.
- Staging needs no `UseActa` and no connection to Acta's database. `AddToActaOutboxAsync` is an extension of the provider package on the provider's own transaction, `SqliteTransaction` here, and the row commits or rolls back with the shop's own writes.
- Staging answers the ref of the job the relay enqueues for the row. Like the shop's own rows, it is provisional until the commit, and it names no job until the relay has carried the row: `GetAsync` answers null until then, and `WaitAsync` throws.
- The staged ref is bare. A database with a name, a ledger in Acta's word, answers the job's ref with the name (`job_...@eu`), so compare it with the staged one by `Bare`.
- The relay is `sys.outbox` on a worker of the job's namespace, registered with `AddOutboxRelay`. It runs every five seconds, which is the pickup floor, since an outbox row wakes no worker. A namespace has at most one source, and the source's provider is independent of the one Acta's database runs on.
- A delivered row is deleted from the outbox. A row the relay cannot deliver stays in the table, quarantined, until an operator requeues or discards it.
- An `IdempotencyKey` on the request works as on a direct enqueue. The outbox does not make execution exactly-once: the handler still owns the idempotency of its side effects.
- The name in `[Job("fulfil-order")]` and the namespace in `[assembly: JobNamespace("external-outbox")]` are stored with every job, and the shop's request names both as strings: a row naming a job no worker has deployed is refused and retried, then quarantined. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FulfilOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `fulfil-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The shop commits an order while Acta's database is down. What happens to the order's job?**

- The commit fails, because the job cannot be written
- The job is lost, and the order has to be placed again
- Its row waits in the shop's outbox table until a relay carries it

<details><summary>Answer</summary>

Its row waits in the shop's outbox table until a relay carries it. Staging writes to the shop's database alone, so the commit never touches Acta's. The program shows it: both orders are staged before its worker starts, and the relay carries the committed one once it runs.

</details>

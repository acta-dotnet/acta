# How to deliver a webhook: retry while the receiver is down, stop when it refuses

## Remember

- The name in `[Job("deliver-webhook")]` and the namespace in `[assembly: JobNamespace("webhook-delivery")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- Every exception Acta has no reason to call final is retried, your own validation error included. `DoNotRetry<T>()` declares a type that is final, once, where the app is wired.
- A declared type, and every type derived from it, ends the job as Failed on the attempt that threw it. Only the thrown exception is matched, never one it wraps.
- Two cases are left to the retries all the same. An attempt whose token was already cancelled, by its timeout or a lost lease, can surface as any exception, so it is retried. And a scheduled job on `Permanent` delivery fails that one firing and goes back to `Idle`.
- `ctx.FailAsync` is the way to end one job from inside its handler for a reason no exception type carries.
- The exception's message is stored as the failure message and shown on the dashboard and in alerts, so keep secrets and personal data out of it.

## Check yourself

**The handler catches the refusal and throws `new InvalidOperationException("delivery failed", refused)`. `DoNotRetry<WebhookRefused>()` is still declared. What does the job do?**

- It fails at once: the refusal is inside the exception
- It is retried until its attempts run out
- It succeeds, because the refusal was caught

<details><summary>Answer</summary>

It is retried until its attempts run out. Only the thrown exception is matched, never one it wraps, and `InvalidOperationException` is not declared.

</details>

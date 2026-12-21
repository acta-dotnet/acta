# How to test that a crash after a reset doesn't charge a customer twice

## Remember

- A step's idempotency key is made from the job and the step's name, and from nothing else. An attempt that runs the step again sends the key the lost attempt sent, also after `ResetStateAsync` cleared the step's record.
- Each firing of a permanent job that resets needs a step name of its own: `$"charge.f{ctx.FiringId:N}"`. One fixed name gives every firing the first firing's key, and a provider that still holds that key answers next month's request with last month's charge.
- `ExpireExecutionLeaseAsync` and `RunRecoveryOnceAsync` are how a test loses an attempt: the lease ends, and recovery hands the job to a new attempt. The run that is lost is started and not awaited, and what it reports afterwards is refused.
- The attempt has to be held at an exact line, after the reset and before the handler returns. The `Pause` the job takes is that line. The application registers the one that holds nothing.
- The names in `[Job("charge-plan")]` and `[Schedule("monthly", ...)]` and the namespace in `[assembly: JobNamespace("crash-after-reset")]` are stored with the job. A new job name makes a new permanent job with a UUID of its own, and that UUID is part of every step key, so a plan charged under a new job name is charged under new keys.

## Check yourself

**The worker dies after `ResetStateAsync` committed and before the firing was recorded as done. What does the next attempt do with the charge step?**

- It skips the step, because the step already ran in this firing
- It runs the step's body again and sends the same idempotency key
- It runs the step's body again and sends a new idempotency key

<details><summary>Answer</summary>

It runs the step's body again and sends the same idempotency key. The reset removed the step's record, so nothing tells the new attempt that the charge was made, and the body runs. The key comes from the job and the step's name, which did not change, so the provider sees a repeated request and answers with the first charge.

</details>

**The step is named `"charge"` in every firing, and the provider keeps every key, as the test's fake does. What happens at next month's firing?**

- The provider charges, because a new firing gets a new key
- The provider answers with last month's charge and charges nothing
- The job fails, because a step of that name was already recorded

<details><summary>Answer</summary>

The provider answers with last month's charge and charges nothing. One name gives one key for as long as the job lives, and a provider that holds the key treats the request as a repeat. `ACTA0160` warns at build for this handler. Putting the firing into the name gives each month a key of its own.

</details>

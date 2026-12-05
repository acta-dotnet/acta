# How to deliver alerts with a transport of your own

## Remember

- The built-in transports are `log` and `slack-webhook`. One of your own is an `IAlertTransport` registered in DI, and a channel names it by its `TransportKind`.
- `SendAsync` answers `Delivered`, `Retryable` or `Permanent` rather than throwing. A retryable send is tried again for a few minutes and then settles `Failed`; a permanent one settles `Failed` at once.
- A send has ten seconds. One that has not answered by then is cancelled and retried, so honor the token and never block the caller.
- Delivery is at least once: a transport can be handed an alert it already sent, after a send whose answer was lost.
- Alerts are delivered by a pass that runs about once a minute, not at the moment the handler raises them.
- Endpoints and credentials stay in configuration. The database stores the channel's name, never where it leads.
- A channel's `MinSeverity`, or `Enabled = false`, suppresses delivery before the transport is asked. To send to Slack, no transport of your own is needed: [Route alerts to Slack from configuration](../405-real-alert-routing/).
- The name in `[Job("check-disk-space")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `CheckDiskSpace` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `check-disk-space-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**The paging service answers 503 for a moment. What should `SendAsync` do?**

- Throw, so the alert pass sees the failure
- Answer `Retryable`, so the send is tried again after a backoff
- Answer `Permanent`, so the alert is not sent twice

<details><summary>Answer</summary>

Answer `Retryable`, so the send is tried again after a backoff. A transport reports an expected failure in its answer; `Permanent` is for a send that can never work, such as a bad endpoint.

</details>

# How to keep calls to a partner API under its quota

## Remember

- The names in `[Job("push-order")]` and `[Job("push-refund")]` and the namespace in `[assembly: JobNamespace("partner-api-quota")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `RateLimit` is `"N/s"`, `"N/m"` or `"N/h"`. It caps how often attempts start, a retry included; `ConcurrencyLimit` caps how many run at once, and a job passes both.
- `RateName` names the meter within the namespace; without it the meter is the job's own name. Jobs that share a meter must declare the same rate.
- A job that arrives early is booked the next free turn. It is not failed and spends no retry, so a backlog drains at the rate.
- The meter can start one second's worth of its rate on top: `10/s` up to 20 in one second, `600/m` up to 610 in a minute. A meter of one per second or slower can start one more than it declares: `60/m` up to 61. A hard cap per second needs half of it declared.

## Check yourself

**The partner blocks an account that makes more than 10 calls in one second. What do the jobs declare?**

- `RateLimit = "10/s"`
- `RateLimit = "5/s"`
- `RateLimit = "20/s"`

<details><summary>Answer</summary>

`RateLimit = "5/s"`. A meter can start one second's worth of its rate at once and then keeps to the rate, so `5/s` starts at most ten in any one second. `10/s` could start twenty.

</details>

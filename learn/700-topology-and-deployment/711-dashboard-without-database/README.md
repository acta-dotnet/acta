# How to run a dashboard with no database of its own

## Remember

- A host whose `AddActa` selects no provider, and whose `AddLedger` lines each give `UseApi` alone, is a hub: with `MapActa` it serves the dashboard and the HTTP API over the databases its lines name, and holds none of its own. A line with a provider, or an `AddWorker`, stops it at startup with a message that names the fix. It runs no worker, migration or deploy, and a `jobs` verb on it prints one line and exits 1.
- Every database a hub reaches is a ledger, Acta's word for a named database: its own application sets the name in `LedgerName`, and the hub's `AddLedger` line carries the same name. A ledger keeps the first name it is given, and a rename is not supported.
- The hub connects to no database when it starts. The browser talks to the hub alone, so a database's API needs no CORS setting and no address the browser can reach. `GET /v1/ledgers` lists the hub's lines and takes no header. Every other route but `GET /v1/capabilities` needs `X-Acta-Ledger` with the name of a database, and answers `400` with `ledger-required` without it.
- A database that does not answer is `502` with `ledger-unreachable` for the requests that name it, and the others answer as before. The dashboard reads it `Unreachable` on its own row.
- The hub first makes every check it makes for a request (the permission, controls enabled, the confirmation), then sends the request on with the caller's `Authorization` header, and that database's API checks it again. A control shows only where the hub and the database both enable controls.
- Here every host answers this machine only, as `LocalOnly` does by default, and nobody signs in. In production the hub and each database's API set `LocalOnly = false` with `RequirePermissions`, and each accepts the caller's token. A database the hub reaches over loopback sees each request as a local one, so with no authorization of its own it rests on the hub's check alone: give it `RequirePermissions` as well. [Put the dashboard behind your sign-in](../../400-observability-and-alerts/414-dashboard-sign-in/) shows the sign-in on one host.
- The name in `[Job("notify-customer")]` and the namespace in `[assembly: JobNamespace("notifications")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `NotifyCustomer` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `notify-customer-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](../../500-payloads/502-job-versions/).

## Check yourself

**Operators sign in at the hub, and the hub checks their permissions. Does each database's API behind it need authorization of its own?**

- No, the hub's check covers the databases behind it
- Yes, each database's API checks the request again and needs `RequirePermissions` too
- Only when the database runs on another machine than the hub

<details><summary>Answer</summary>

Yes, each database's API checks the request again and needs `RequirePermissions` too. The hub sends the request on with the caller's `Authorization` header, and both ends check it. A database the hub reaches over loopback sees each request as a local one, so with no authorization of its own it rests on the hub's check alone. On another machine its API has to set `LocalOnly = false`, and then its startup throws without authorization unless `Advanced.UnsafeAllowAnonymousRemoteAccess` is set.

</details>

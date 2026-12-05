# How to reach two Acta databases through one API

## Remember

- Acta calls a named database a ledger. `LedgerName` names the database at the host's first start, and the name is permanent: a ledger keeps the first name it is given, every ref it hands out carries it (`job_...@us`), and a host configured with another name is refused. Every ref Acta stores stays bare, so naming a ledger changes no row but its own.
- Naming a database makes its callers send the header: a host whose ledger has a name answers a request only when its `X-Acta-Ledger` header names a ledger, and answers 400 with `reasonCode` `ledger-required` without it. `GET /v1/ledgers` and `GET /v1/capabilities` need no header.
- For a ledger an `AddLedger` line reaches with `UseApi`, the host first makes every check it makes for its own ledger, then sends the request on to that ledger's API with the caller's `Authorization` header and answers with its answer, marked `X-Acta-Ledger` with the ledger's name. Any other name answers 400 with `ledger-mismatch`, and a ledger that does not answer 502 with `ledger-unreachable`.
- A host with a `UseApi` line sets its own `LedgerName`, and no line carries the host's own name: both are checked when the host starts, the one time it reads the lines. The HTTP API and the dashboard reach another ledger through a `UseApi` line alone; `jobs.For("us")` in C# takes only a line with a provider.
- With `RequirePermissions` both ends check the caller: the host a request arrives at, and then the ledger it is sent on to, each reading the same scopes from the caller's token through `AddActaScopePolicies()`. A ledger's name in the middle of a scope holds it on that ledger alone: `acta.us.read` is read on `us`.
- This program checks no caller. `us` sees each request `eu` sends on over loopback as a local one, so with no authorization of its own it rests on `eu`'s check alone: give it `RequirePermissions` as well. The program runs both hosts in one process, on `acta-two-databases-one-api-eu.db` and `acta-two-databases-one-api-us.db` in the temp folder; delete both to start over.
- The name in `[Job("say-hello")]` and the namespace in `[assembly: JobNamespace("two-databases-one-api")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

**A caller sends `GET /v1/jobs` to `eu` with no `X-Acta-Ledger` header. What does `eu` answer?**

- The jobs of `eu`, since the request came to `eu`
- 400 with `reasonCode` `ledger-required`
- The jobs of every ledger `eu` reaches

<details><summary>Answer</summary>

400 with `reasonCode` `ledger-required`. A host whose ledger has a name answers only a request that names a ledger, its own included, so every caller of a named database sends the header. `GET /v1/ledgers` and `GET /v1/capabilities` are the routes that need none.

</details>

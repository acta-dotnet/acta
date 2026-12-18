# Security policy

## Supported versions

Only the **latest published version** receives fixes; there are no backports to earlier versions.
Until 1.0.0 ships, that is the latest release candidate; from 1.0.0 on, nothing earlier is supported.

| Version | Supported |
|---|---|
| Latest published version | Yes |
| Earlier versions | No |

The data model, the schema and the persisted codes, is frozen from 1.0, and a supported-versions window is stated properly.
The support matrix, supported .NET target, and the patch policy that takes effect at 1.0 are stated in [docs/compatibility-and-support.md](./docs/compatibility-and-support.md), which tables what a 1.x release may and may not change under the [freeze policy](./docs/compatibility-and-support.md#freeze-policy).

## Reporting a vulnerability

Report privately through GitHub's **[Report a vulnerability](https://github.com/acta-dotnet/acta/security/advisories/new)** form, which opens a private advisory visible only to the maintainer.
Please do not open a public issue for a security problem.

Useful in a report: the affected version, the provider (PostgreSQL / SQL Server / SQLite), whether the dashboard or HTTP API is exposed beyond localhost, and the smallest reproduction you have.

## What to expect

Acta has one maintainer who owns all of it, so the commitment is best-effort, with no response time promised: acknowledgement when the report is read, an assessment of whether it is exploitable and how, and a fix in the next published version once confirmed.
If a report turns out not to be a vulnerability, you will get the reasoning rather than silence.

## Scope

Things that are in scope:

- Anything that lets the engine itself read, claim, or alter one namespace's or tenant's work through another's (tenant identity scopes data; it does not authorize callers, see below).
- SQL injection or parameter-binding escapes in any provider.
- Privilege escalation through the operator HTTP API or dashboard controls.
- A durable-state corruption reachable from ordinary API use.

Things that are **not** vulnerabilities, because they are documented design boundaries:

- **The dashboard and API ship without authentication.**
  They are local-only by default (a loopback peer that names the host as `localhost` or an IP address) and fail closed when exposed remotely without host authorization through `ConfigureEndpoints` or the explicit unsafe opt-in; the host owns authentication and authorization.
  Exposing them publicly without configuring that is a deployment choice, not a flaw.
  See `docs/operator-guide.md`.
- **Execution is at-least-once.**
  A handler can run more than once, so external side effects need idempotency or reconciliation.
  See `docs/known-limitations.md`.
- **The tenant field is not a security boundary.**
  Acta validates, persists, and propagates tenant identity; it does not authorize callers or filter application data.
  Separate residency or blast radius takes separate stores or deployments.
  See `docs/developer-guide.md`.
- **Job payloads are stored as supplied.**
  Acta does not encrypt them; a payload containing secrets is readable by anyone with database access, unless a codec of your own encrypts it.
  See "Custom codecs" in `docs/developer-guide.md`.

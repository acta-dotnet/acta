using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// The control contract as a table of real requests: every reachable outcome of every control verb,
/// issued against the in-process host and read back through the declared response type. The other
/// endpoint tests assert what one verb does; this one asserts that what the endpoint graph
/// <em>declares</em> and what the server <em>sends</em> are the same document, which is what
/// <c>openapi.json</c> is generated from and what a 1.0 client is entitled to.
/// </summary>
/// <remarks>
/// Three properties hold together, and each is a separate fact:
/// every row's real response carries the declared type and nothing else; every control route is in
/// the table; and every declared JSON response on a control route is reached by some row. So a new
/// verb fails the second fact until it is listed, a new status fails the third until it is exercised,
/// and a declaration that does not match the wire fails the first.
/// </remarks>
public sealed class ControlContractTests
{
    private const string Prefix = "/acta/api/v1";
    private const string Confirm = "X-Acta-Control";

    private static readonly string Found = FakeJobs.FoundJobRef.ToString();
    private static readonly string Missing = FakeJobs.MissingJobRef.ToString();
    private static readonly string Blocked = FakeJobs.RejectedJobRef.ToString();
    private static readonly string KnownAlert = FakeAlerts.KnownAlertRef.ToString();
    private static readonly string UnknownAlert = default(AlertRef).ToString();

    /// <summary>The shared error model every route under the API group declares.</summary>
    private static readonly Type Problem = typeof(Microsoft.AspNetCore.Mvc.ProblemDetails);

    /// <summary>The control statuses this contract covers: the ones that carry a family envelope.</summary>
    private static readonly int[] OutcomeStatuses =
    [
        StatusCodes.Status200OK,
        StatusCodes.Status201Created,
        StatusCodes.Status202Accepted,
        StatusCodes.Status404NotFound,
        StatusCodes.Status409Conflict,
    ];

    /// <summary>
    /// One row: a real request, the outcome it stages, and the (status, type) pair the endpoint has
    /// to declare for it. <paramref name="Action"/> is null for the read whose response carries no
    /// action (the input template).
    /// </summary>
    private sealed record Case(
        string Family,
        string Route,
        string Method,
        string Outcome,
        string Path,
        int Status,
        Type Declared,
        string? Action,
        object? Body = null,
        int? Version = null,
        Action<FakeOperations>? Stage = null,
        string? MediaType = null
    );

    private static readonly object Reason = new { reasonMessage = "because" };

    // Rows run in order against one shared fake, and a row's Stage mutates it, so the table is
    // order-dependent by construction. Every row that depends on staged state sets it, and the two
    // enqueue rows read the dedup match the row before them created, so the order is load-bearing
    // there on purpose. Give a new row its own Stage rather than relying on what ran before it.
    private static IReadOnlyList<Case> Table { get; } =
    [
        .. JobVerb("pause", typeof(PauseJobResponse)),
        .. JobVerb("resume", typeof(ResumeJobResponse)),
        .. JobVerb("restart", typeof(RestartJobResponse)),
        .. JobVerb("cancel", typeof(CancelJobResponse)),
        .. JobVerb("reschedule", typeof(RescheduleJobResponse), new { nextRunAtUtc = "2030-01-01T00:00:00Z", reasonMessage = "because" }),
        .. JobVerb("reprioritize", typeof(ReprioritizeJobResponse), new { priority = "high", reasonMessage = "because" }),
        .. JobVerbVersionConflict("pause", typeof(PauseJobResponse), new JsonObject { ["reasonMessage"] = "because" }),
        .. JobVerbVersionConflict(
            "reschedule",
            typeof(RescheduleJobResponse),
            new JsonObject { ["nextRunAtUtc"] = "2030-01-01T00:00:00Z", ["reasonMessage"] = "because" }
        ),
        .. JobVerbVersionConflict(
            "reprioritize",
            typeof(ReprioritizeJobResponse),
            new JsonObject { ["priority"] = "high", ["reasonMessage"] = "because" }
        ),
        .. JobSignal(),
        .. JobInput(),
        .. Enqueue(),
        .. EnqueueBatch(),
        .. ScheduleUpsert(),
        .. ScheduleRemove(),
        .. ScheduleVerb("pause", typeof(PauseScheduleResponse)),
        .. ScheduleVerb("resume", typeof(ResumeScheduleResponse), rejects: false),
        .. ScheduleVerb("trigger", typeof(TriggerScheduleResponse), repeats: false),
        .. CalendarDraft(),
        .. CalendarVerb("publish", typeof(PublishCalendarResponse), "version-conflict", static expected => new
        {
            expectedCurrentVersion = expected,
            candidateVersion = 2,
            reasonMessage = "because",
        }),
        .. CalendarVerb(
            "archive",
            typeof(ArchiveCalendarResponse),
            "rejected",
            static expected => new { expectedCurrentVersion = expected, reasonMessage = "because" },
            answersAlreadyInState: false
        ),
        .. DefinitionOverrides(),
        .. DefinitionRetire(),
        .. AlertVerb("acknowledge", typeof(AcknowledgeAlertResponse)),
        .. AlertVerb("resolve", typeof(ResolveAlertResponse)),
        .. OutboxVerb("requeue", typeof(RequeueOutboxResponse)),
        .. OutboxVerb("discard", typeof(DiscardOutboxResponse), new { all = true, reasonMessage = "because" }),
        .. AdminVerb("namespaces", "/namespaces/{jobNamespace}", "billing", "suspend", typeof(SuspendNamespaceResponse), 4),
        .. AdminVerb("namespaces", "/namespaces/{jobNamespace}", "billing", "resume", typeof(ResumeNamespaceResponse), 4),
        .. AdminUpdate("namespaces", "/namespaces/{jobNamespace}", "billing", "ownerTeam", "payments", typeof(UpdateNamespaceResponse)),
        .. AdminVerb("tenants", "/tenants/{tenantName}", "cust-001", "suspend", typeof(SuspendTenantResponse), 1),
        .. AdminVerb("tenants", "/tenants/{tenantName}", "cust-001", "resume", typeof(ResumeTenantResponse), 1),
        .. AdminUpdate("tenants", "/tenants/{tenantName}", "cust-001", "displayName", "Acme", typeof(UpdateTenantResponse)),
        .. TenantRegistration(),
        .. Tags("/jobs/{jobRef}", $"/jobs/{Found}"),
        .. Tags("/definitions/{jobNamespace}/{jobName}", "/definitions/billing/send-invoice"),
        .. Tags("/namespaces/{jobNamespace}", "/namespaces/billing"),
        .. Tags("/tenants/{tenantName}", "/tenants/cust-001"),
        .. MalformedRefs(),
        .. InputTemplate(),
        // The body-reading routes all share one JSON-only check, so one row covers the code it
        // answers with; the declaration it is read against is the one every body brings.
        new(
            "jobs",
            "/jobs/{jobRef}/pause",
            "POST",
            "unsupportedMediaType",
            $"/jobs/{Found}/pause",
            StatusCodes.Status415UnsupportedMediaType,
            Problem,
            null,
            "{}",
            MediaType: "text/plain"
        ),
    ];

    // The input-template read names a definition by its path, so its only other answer is the 404 for
    // a job this host has no assembly for.
    private static IEnumerable<Case> InputTemplate()
    {
        const string route = "/definitions/{jobNamespace}/{jobName}/input-template";
        return
        [
            new(
                "definitions",
                route,
                "GET",
                "template",
                "/definitions/billing/send-invoice/input-template",
                StatusCodes.Status200OK,
                typeof(GetDefinitionInputTemplateResponse),
                null
            ),
            new(
                "definitions",
                route,
                "GET",
                "not-found",
                "/definitions/billing/unknown/input-template",
                StatusCodes.Status404NotFound,
                Problem,
                null
            ),
        ];
    }

    /// <summary>
    /// The other half of the split, one row per branch that parses a ref-typed route segment. A ref
    /// this API cannot parse names nothing, and it is caller input, so it is a 400 problem document -
    /// which is what leaves 404 free to mean an addressable ref that is simply not there, and lets
    /// the families above declare one envelope for their whole 404.
    /// </summary>
    private static IEnumerable<Case> MalformedRefs()
    {
        static Case Row(string family, string route, string method, string path, object? body) =>
            new(family, route, method, "malformedRef", path, StatusCodes.Status400BadRequest, Problem, null, body);

        object upsert = new { value = "prod" };
        return
        [
            Row("jobs", "/jobs/{jobRef}/pause", "POST", "/jobs/not-a-ref/pause", Reason),
            Row("jobs", "/jobs/{jobRef}/reschedule", "POST", "/jobs/not-a-ref/reschedule", Reason),
            Row("jobs", "/jobs/{jobRef}/reprioritize", "POST", "/jobs/not-a-ref/reprioritize", Reason),
            Row("jobs", "/jobs/{jobRef}/input", "PUT", "/jobs/not-a-ref/input", Reason),
            Row("jobs", "/jobs/{jobRef}/signals/{signalName}", "POST", "/jobs/not-a-ref/signals/approval", null),
            Row("jobs", "/jobs/{jobRef}/signals/{signalName}", "DELETE", "/jobs/not-a-ref/signals/approval", null),
            Row("alerts", "/alerts/{alertRef}/acknowledge", "POST", "/alerts/not-a-ref/acknowledge", Reason),
            Row("alerts", "/alerts/{alertRef}/resolve", "POST", "/alerts/not-a-ref/resolve", Reason),
            Row("tags", "/jobs/{jobRef}/tags/{tagName}", "PUT", "/jobs/not-a-ref/tags/env", upsert),
        ];
    }

    // Applied, rejected, and not-found at one job route: the fake answers by ref, so the three
    // outcomes are three refs against the same verb. The fourth, a version conflict, has rows of its
    // own.
    private static IEnumerable<Case> JobVerb(string verb, Type declared, object? body = null)
    {
        var route = $"/jobs/{{jobRef}}/{verb}";
        return
        [
            Job(declared, route, "applied", $"/jobs/{Found}/{verb}", StatusCodes.Status200OK, "applied", body ?? Reason),
            Job(declared, route, "rejected", $"/jobs/{Blocked}/{verb}", StatusCodes.Status409Conflict, "rejected", body ?? Reason),
            Job(declared, route, "not-found", $"/jobs/{Missing}/{verb}", StatusCodes.Status404NotFound, "not-found", body ?? Reason),
        ];
    }

    // The optional CAS token's own 409: same envelope as a status rejection, a different action, and
    // the row's current version so the caller retries without a re-read.
    private static IEnumerable<Case> JobVerbVersionConflict(string verb, Type declared, JsonObject body)
    {
        body["expectedVersion"] = FakeJobs.CurrentJobVersion + 5;
        return
        [
            new(
                "jobs",
                $"/jobs/{{jobRef}}/{verb}",
                "POST",
                "version-conflict",
                $"/jobs/{Found}/{verb}",
                StatusCodes.Status409Conflict,
                declared,
                "version-conflict",
                body,
                FakeJobs.CurrentJobVersion
            ),
        ];
    }

    // A signal raise carries the caller's own JSON verbatim, so its body is a raw value rather than a
    // reason envelope; an absent body is a presence-only signal, which is the simplest of the three.
    private static IEnumerable<Case> JobSignal()
    {
        const string route = "/jobs/{jobRef}/signals/{signalName}";
        return
        [
            Job(typeof(RaiseJobSignalResponse), route, "applied", $"/jobs/{Found}/signals/approval", StatusCodes.Status200OK, "applied"),
            Job(
                typeof(RaiseJobSignalResponse),
                route,
                "rejected",
                $"/jobs/{Blocked}/signals/approval",
                StatusCodes.Status409Conflict,
                "rejected"
            ),
            Job(
                typeof(RaiseJobSignalResponse),
                route,
                "not-found",
                $"/jobs/{Missing}/signals/approval",
                StatusCodes.Status404NotFound,
                "not-found"
            ),
            // The clear's DELETE on the same route answers the same three outcomes in its own envelope.
            Job(
                typeof(ClearJobSignalResponse),
                route,
                "applied",
                $"/jobs/{Found}/signals/approval",
                StatusCodes.Status200OK,
                "applied"
            ) with
            {
                Method = "DELETE",
            },
            Job(
                typeof(ClearJobSignalResponse),
                route,
                "rejected",
                $"/jobs/{Blocked}/signals/approval",
                StatusCodes.Status409Conflict,
                "rejected"
            ) with
            {
                Method = "DELETE",
            },
            Job(
                typeof(ClearJobSignalResponse),
                route,
                "not-found",
                $"/jobs/{Missing}/signals/approval",
                StatusCodes.Status404NotFound,
                "not-found"
            ) with
            {
                Method = "DELETE",
            },
        ];
    }

    // The input update's verb refuses a job whose stored input is none, as the store does, so the
    // rejection is staged on the fake's StoredInput rather than by ref.
    private static IEnumerable<Case> JobInput()
    {
        const string route = "/jobs/{jobRef}/input";
        object body = new { input = new { json = new { invoiceId = 1 } }, reasonMessage = "because" };
        Case[] cases =
        [
            Job(
                typeof(UpdateJobInputResponse),
                route,
                "applied",
                $"/jobs/{Found}/input",
                StatusCodes.Status200OK,
                "applied",
                body,
                WithStoredInput
            ),
            Job(
                typeof(UpdateJobInputResponse),
                route,
                "rejected",
                $"/jobs/{Found}/input",
                StatusCodes.Status409Conflict,
                "rejected",
                body,
                WithoutStoredInput
            ),
            Job(
                typeof(UpdateJobInputResponse),
                route,
                "not-found",
                $"/jobs/{Missing}/input",
                StatusCodes.Status404NotFound,
                "not-found",
                body
            ),
        ];
        return cases.Select(update => update with { Method = "PUT" });
    }

    private static void WithStoredInput(FakeOperations fakes) =>
        fakes.Jobs.StoredInput = JobPayload.FromBytes(JobPayloadFormat.Json, System.Text.Encoding.UTF8.GetBytes("{}"));

    private static void WithoutStoredInput(FakeOperations fakes) => fakes.Jobs.StoredInput = null;

    private static Case Job(
        Type declared,
        string route,
        string outcome,
        string path,
        int status,
        string action,
        object? body = null,
        Action<FakeOperations>? stage = null
    ) => new("jobs", route, "POST", outcome, path, status, declared, action, body, Stage: stage);

    // Enqueue is control-gated but creates a job rather than transitioning one, so its two outcomes
    // are inserted and deduplicated. Its rejection stays a problem document (the guard reports why the
    // namespace or tenant refuses the work), which is why no 409 row appears here.
    private static IEnumerable<Case> Enqueue()
    {
        object body = new
        {
            jobNamespace = "billing",
            jobName = "send-invoice",
            idempotencyKey = "invoice-9",
        };
        return
        [
            new("jobs", "/jobs", "POST", "inserted", "/jobs", StatusCodes.Status201Created, typeof(EnqueueJobResponse), "inserted", body),
            // Second request, same idempotency key: the fake matches the first exactly as the store does.
            new(
                "jobs",
                "/jobs",
                "POST",
                "deduplicated",
                "/jobs",
                StatusCodes.Status200OK,
                typeof(EnqueueJobResponse),
                "deduplicated",
                body
            ),
        ];
    }

    // Dynamic schedule upsert answers 201 on insert and 200 on update (using FakeSchedules' per-key created set),
    // 404 when the target definition is absent, and 409 when a code-declared schedule refuses runtime modification.
    private static IEnumerable<Case> ScheduleUpsert()
    {
        const string route = "/schedules/{jobNamespace}/{jobName}/{scheduleName}";
        static Case Row(string outcome, string scheduleName, int status, string action, int? version = null) =>
            new(
                "schedules",
                route,
                "PUT",
                outcome,
                $"/schedules/billing/send-invoice/{scheduleName}",
                status,
                typeof(UpsertScheduleResponse),
                action,
                new { expression = "0 9 * * *", reasonMessage = "because" },
                version
            );
        return
        [
            Row("created", "acme-daily", StatusCodes.Status201Created, "applied", 1),
            Row("updated", "acme-daily", StatusCodes.Status200OK, "applied", 2),
            Row("not-found", "missing", StatusCodes.Status404NotFound, "not-found"),
            Row("rejected", "rejected", StatusCodes.Status409Conflict, "rejected"),
        ];
    }

    // Dynamic schedule remove hard-deletes a dynamic schedule (200), answers 404 when absent, and 409 for code-declared.
    private static IEnumerable<Case> ScheduleRemove()
    {
        const string route = "/schedules/{jobNamespace}/{jobName}/{scheduleName}";
        static Case Row(string outcome, string scheduleName, int status, string action) =>
            new(
                "schedules",
                route,
                "DELETE",
                outcome,
                $"/schedules/billing/send-invoice/{scheduleName}?reasonMessage=because",
                status,
                typeof(RemoveScheduleResponse),
                action,
                null
            );
        return
        [
            Row("applied", "acme-daily", StatusCodes.Status200OK, "applied"),
            Row("not-found", "missing", StatusCodes.Status404NotFound, "not-found"),
            Row("rejected", "rejected", StatusCodes.Status409Conflict, "rejected"),
        ];
    }

    // A schedule name of "missing" reads as absent, "rejected" as a forbidden transition and "unchanged" as already
    // as asked, so each verb stages its outcomes by name. Resume refuses no transition, so it has no 409, and a
    // trigger always fires, so it never answers already-in-state.
    private static IEnumerable<Case> ScheduleVerb(string verb, Type declared, bool rejects = true, bool repeats = true)
    {
        var route = $"/schedules/{{jobNamespace}}/{{jobName}}/{{scheduleName}}/{verb}";
        string Path(string scheduleName) => $"/schedules/billing/send-invoice/{scheduleName}/{verb}";
        Case[] rows =
        [
            Schedule(route, "applied", Path("nightly"), StatusCodes.Status200OK, declared, "applied", Reason),
            Schedule(route, "rejected", Path("rejected"), StatusCodes.Status409Conflict, declared, "rejected", Reason),
            Schedule(route, "not-found", Path("missing"), StatusCodes.Status404NotFound, declared, "not-found", Reason),
            Schedule(route, "already-in-state", Path("unchanged"), StatusCodes.Status200OK, declared, "already-in-state", Reason),
        ];
        return rows.Where(row =>
            (rejects || row.Status != StatusCodes.Status409Conflict) && (repeats || row.Outcome != "already-in-state")
        );
    }

    private static Case Schedule(
        string route,
        string outcome,
        string path,
        int status,
        Type declared,
        string action,
        object body,
        int? version = null
    ) => new("schedules", route, "POST", outcome, path, status, declared, action, body, version);

    // Batch enqueue answers 200 with all item outcomes, or a 409 problem when a guard rejects any row.
    private static IEnumerable<Case> EnqueueBatch()
    {
        object body = new { jobs = new[] { new { jobNamespace = "billing", jobName = "send-invoice" } } };
        return
        [
            new("jobs", "/jobs/batch", "POST", "batch", "/jobs/batch", StatusCodes.Status200OK, typeof(EnqueueJobsResponse), null, body),
        ];
    }

    // Saving a draft creates a new version (201), matches an unchanged latest (200), conflicts on version or role (409),
    // or rejects an invalid definition with problems (422).
    private static IEnumerable<Case> CalendarDraft()
    {
        const string route = "/calendars/{jobNamespace}/{calendarName}/drafts";
        static object Body(int expected) =>
            new
            {
                role = "availability",
                definition = new { kind = "weekly-availability" },
                expectedLatestVersion = expected,
                reasonMessage = "because",
            };
        static Case Row(string outcome, string calendarName, int status, int expected) =>
            new(
                "calendars",
                route,
                "POST",
                outcome,
                $"/calendars/billing/{calendarName}/drafts",
                status,
                typeof(SaveCalendarDraftResponse),
                outcome,
                Body(expected)
            );
        return
        [
            Row("applied", "office-hours", StatusCodes.Status201Created, 1),
            Row("already-in-state", "unchanged", StatusCodes.Status200OK, 1),
            Row("version-conflict", "office-hours", StatusCodes.Status409Conflict, 999),
            Row("rejected", "rejected", StatusCodes.Status422UnprocessableEntity, 1),
        ];
    }

    // A calendar name of "missing" reads as absent and "rejected" as refused, and an expected version of 999 is stale, so
    // each verb stages its 409 the way it can answer one. A draft creates its family, so it has no 404.
    private static IEnumerable<Case> CalendarVerb(
        string verb,
        Type declared,
        string conflict,
        Func<int, object> body,
        bool answersNotFound = true,
        bool answersAlreadyInState = true
    )
    {
        var route = $"/calendars/{{jobNamespace}}/{{calendarName}}/{verb}";
        Case Row(string outcome, string calendarName, int status, int expected) =>
            new(
                "calendars",
                route,
                "POST",
                outcome,
                $"/calendars/billing/{calendarName}/{verb}",
                status,
                declared,
                outcome,
                body(expected)
            );
        Case[] rows =
        [
            Row("applied", "office-hours", StatusCodes.Status200OK, 1),
            conflict == "rejected"
                ? Row("rejected", "rejected", StatusCodes.Status409Conflict, 1)
                : Row("version-conflict", "office-hours", StatusCodes.Status409Conflict, 999),
            Row("not-found", "missing", StatusCodes.Status404NotFound, 1),
            Row("already-in-state", "unchanged", StatusCodes.Status200OK, 1),
        ];
        return rows.Where(row =>
            (answersNotFound || row.Status != StatusCodes.Status404NotFound) && (answersAlreadyInState || row.Outcome != "already-in-state")
        );
    }

    // Both definition verbs answer the definition's version after the attempt: one past the expected on
    // an apply, the current one on a conflict.
    private static IEnumerable<Case> DefinitionOverrides()
    {
        const string route = "/definitions/{jobNamespace}/{jobName}/overrides";
        static Case Row(string outcome, string path, int status, string action, int expectedVersion, int? version) =>
            new(
                "definitions",
                route,
                "PUT",
                outcome,
                path,
                status,
                typeof(UpdateDefinitionOverridesResponse),
                action,
                new
                {
                    expectedVersion,
                    overrides = new DefinitionPolicyOverrides(),
                    reasonMessage = "because",
                },
                version
            );
        return
        [
            Row("applied", "/definitions/billing/send-invoice/overrides", StatusCodes.Status200OK, "applied", 1, 2),
            Row(
                "version-conflict",
                "/definitions/billing/send-invoice/overrides",
                StatusCodes.Status409Conflict,
                "version-conflict",
                999,
                2
            ),
            Row("not-found", "/definitions/billing/missing/overrides", StatusCodes.Status404NotFound, "not-found", 1, null),
        ];
    }

    private static IEnumerable<Case> DefinitionRetire()
    {
        const string route = "/definitions/{jobNamespace}/{jobName}/retire";
        static Case Row(string outcome, string path, int status, string action, int expectedVersion, int? version) =>
            new(
                "definitions",
                route,
                "POST",
                outcome,
                path,
                status,
                typeof(RetireDefinitionResponse),
                action,
                new { expectedVersion, reasonMessage = "because" },
                version
            );
        return
        [
            Row("applied", "/definitions/billing/send-invoice/retire", StatusCodes.Status200OK, "applied", 1, 2),
            Row("version-conflict", "/definitions/billing/send-invoice/retire", StatusCodes.Status409Conflict, "version-conflict", 999, 2),
            Row("not-found", "/definitions/billing/missing/retire", StatusCodes.Status404NotFound, "not-found", 1, null),
        ];
    }

    // Acknowledge and resolve are idempotent, so they have no rejection: only applied and not-found.
    private static IEnumerable<Case> AlertVerb(string verb, Type declared)
    {
        var route = $"/alerts/{{alertRef}}/{verb}";
        Case Row(string outcome, string alertRef, int status, string action) =>
            new("alerts", route, "POST", outcome, $"/alerts/{alertRef}/{verb}", status, declared, action, Reason);
        return
        [
            Row("applied", KnownAlert, StatusCodes.Status200OK, "applied"),
            Row("not-found", UnknownAlert, StatusCodes.Status404NotFound, "not-found"),
        ];
    }

    // The outbox verbs park a durable command the next relay pass applies, so their success is 202
    // rather than 200; the other two outcomes are the usual pair.
    private static IEnumerable<Case> OutboxVerb(string verb, Type declared, object? body = null)
    {
        var route = $"/outbox/{{jobNamespace}}/{verb}";
        Case Row(string outcome, string jobNamespace, int status, string action) =>
            new("outbox", route, "POST", outcome, $"/outbox/{jobNamespace}/{verb}", status, declared, action, body ?? Reason);
        return
        [
            Row("accepted", "billing", StatusCodes.Status202Accepted, "accepted"),
            Row("rejected", "rejected", StatusCodes.Status409Conflict, "rejected"),
            Row("not-found", "missing", StatusCodes.Status404NotFound, "not-found"),
        ];
    }

    // Suspend and resume take no expected version, so a version conflict is not among their outcomes; an applied one answers
    // the target's version after one change.
    private static IEnumerable<Case> AdminVerb(string family, string routePrefix, string key, string verb, Type declared, int version)
    {
        var route = $"{routePrefix}/{verb}";
        return
        [
            Admin(
                declared,
                family,
                route,
                "POST",
                "applied",
                $"{Path(routePrefix, key)}/{verb}",
                StatusCodes.Status200OK,
                "applied",
                Reason,
                version
            ),
            Admin(
                declared,
                family,
                route,
                "POST",
                "not-found",
                $"{Path(routePrefix, "missing")}/{verb}",
                StatusCodes.Status404NotFound,
                "not-found",
                Reason
            ),
        ];
    }

    // The update is the one admin verb with a CAS token, so it is the one that can version-conflict; a
    // stale expectedVersion of 999 is how both admin fakes stage that outcome.
    private static IEnumerable<Case> AdminUpdate(string family, string route, string key, string field, string value, Type declared)
    {
        JsonObject Body(int expectedVersion) => new() { [field] = value, ["expectedVersion"] = expectedVersion };
        return
        [
            Admin(declared, family, route, "PUT", "applied", Path(route, key), StatusCodes.Status200OK, "applied", Body(1), 2),
            Admin(
                declared,
                family,
                route,
                "PUT",
                "version-conflict",
                Path(route, key),
                StatusCodes.Status409Conflict,
                "version-conflict",
                Body(999),
                5
            ),
            Admin(declared, family, route, "PUT", "not-found", Path(route, "missing"), StatusCodes.Status404NotFound, "not-found", Body(1)),
        ];
    }

    private static Case Admin(
        Type declared,
        string family,
        string route,
        string method,
        string outcome,
        string path,
        int status,
        string action,
        object body,
        int? version = null
    ) => new(family, route, method, outcome, path, status, declared, action, body, version);

    // Registration is insert-or-get: 200 either way, and the action says whether this call created the tenant.
    private static IEnumerable<Case> TenantRegistration()
    {
        static Case Row(string outcome, string tenantName, string action) =>
            new(
                "tenants",
                "/tenants",
                "POST",
                outcome,
                "/tenants",
                StatusCodes.Status200OK,
                typeof(RegisterTenantResponse),
                action,
                new { tenantName }
            );

        return [Row("registered", "cust-002", "applied"), Row("already-registered", "cust-001", "already-in-state")];
    }

    // Every taggable entity carries the same two mutations answering the same two ways, so the target
    // is the only thing that varies across the fourteen tag routes.
    private static IEnumerable<Case> Tags(string routePrefix, string pathPrefix)
    {
        Case Row(string method, string routeSuffix, string pathSuffix, int status, string action, object? body) =>
            new(
                "tags",
                routePrefix + routeSuffix,
                method,
                action,
                pathPrefix + pathSuffix,
                status,
                method == "PUT" ? typeof(UpsertTagResponse) : typeof(RemoveTagResponse),
                action,
                body,
                Stage: status == StatusCodes.Status200OK ? TagApplies : TagTargetMissing
            );

        object upsert = new { value = "prod" };
        return
        [
            Row("PUT", "/tags/{tagName}", "/tags/env", StatusCodes.Status200OK, "applied", upsert),
            Row("PUT", "/tags/{tagName}", "/tags/env", StatusCodes.Status404NotFound, "not-found", upsert),
            Row("DELETE", "/tags/{tagName}", "/tags/env", StatusCodes.Status200OK, "applied", null),
            Row("DELETE", "/tags/{tagName}", "/tags/env", StatusCodes.Status404NotFound, "not-found", null),
        ];
    }

    private static void TagApplies(FakeOperations fakes) => fakes.Tags.MutationAction = ControlAction.Applied;

    private static void TagTargetMissing(FakeOperations fakes) => fakes.Tags.MutationAction = ControlAction.NotFound;

    private static string Path(string route, string key) => route[..route.IndexOf('{', StringComparison.Ordinal)] + key;

    [Fact]
    public async Task Every_control_outcome_answers_with_its_declared_type()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);
        await using var _ = app;
        var declared = Declarations(app);
        var failures = new List<string>();

        // A table that lost its rows, or a graph read that found no declarations, would pass every
        // check below by having nothing to check. The floors sit just under the counts a deleted verb
        // leaves (rc.7 deleted the schedule overrides), so they pin the traversal without pinning a family.
        Assert.True(Table.Count > 90, $"the contract table holds only {Table.Count} rows; it lost its families.");
        Assert.True(declared.Count > 50, $"the endpoint graph declared only {declared.Count} JSON responses; the read is broken.");

        // The required-member check below reads the committed document by type name, so a renamed
        // envelope would quietly leave it with nothing to require. Every declared type has required
        // members; a problem requires only its status.
        var unrequired = Table
            .Select(row => row.Declared)
            .Distinct()
            .Where(type => RequiredMembers(type).Count == 0)
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        Assert.True(
            unrequired.Count == 0,
            $"{ContractDocument} marks no member of [{Listed(unrequired)}] required, so the wire check has nothing to "
                + "assert for them. Either the document drifted from the type's name, or the type stopped promising anything."
        );

        foreach (var row in Table)
        {
            row.Stage?.Invoke(fakes);
            using var request = Request(row);
            var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            var where = $"{row.Method} {row.Route} ({row.Outcome})";

            if ((int)response.StatusCode != row.Status)
            {
                failures.Add($"{where}: expected {row.Status}, got {(int)response.StatusCode}. Body: {body}");
            }
            else if (!declared.Contains(new Declaration(row.Route, row.Method, row.Status, row.Declared)))
            {
                failures.Add($"{where}: the endpoint does not declare {row.Declared.Name} for {row.Status}.");
            }
            else if (Mismatch(body, row) is { } problem)
            {
                failures.Add($"{where}: {problem}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task Every_control_route_is_in_the_table()
    {
        var (controls, _) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using var __ = controls;

        var readSurface = ReadSignatures(controls);
        var covered = new HashSet<string>(Table.Select(row => $"{row.Method} {row.Route}"), StringComparer.Ordinal);
        var control = Signatures(controls).Where(signature => !readSurface.Contains(signature)).ToList();
        var uncovered = control.Where(signature => !covered.Contains(signature)).OrderBy(s => s, StringComparer.Ordinal).ToList();

        // A walk that read no permission would leave nothing to cover and pass vacuously.
        Assert.True(control.Count > 30, $"only {control.Count} routes need more than read; the permission read is broken.");
        Assert.True(
            uncovered.Count == 0,
            "A control route with no row in the contract table. Every control route answers something; "
                + "add its outcomes as rows so the contract it declares is the contract it serves.\n\n"
                + string.Join("\n", uncovered)
        );
    }

    [Fact]
    public async Task Every_declared_control_response_is_exercised()
    {
        var (controls, _) = await TestDashboardHost.StartAsync(options => options.EnableControls = true);
        await using var __ = controls;

        var readSurface = ReadSignatures(controls);
        var exercised = new HashSet<Declaration>(Table.Select(row => new Declaration(row.Route, row.Method, row.Status, row.Declared)));
        var control = Declarations(controls)
            .Where(d => !readSurface.Contains($"{d.Method} {d.Route}"))
            // ProblemDetails is the shared error model (400, 403, 413, 415, 500, 503), declared by
            // the API group, the route shapes, and the bodies rather than as a family's own outcome,
            // so requiring a request per route for each would be requiring a fault per route. The
            // malformed-ref rows exercise the one problem status this table does own.
            .Where(d => OutcomeStatuses.Contains(d.Status) && d.Type != Problem)
            .ToList();
        var unexercised = control
            .Where(d => !exercised.Contains(d))
            .Select(d => $"{d.Method} {d.Route}: {d.Status} declares {d.Type.Name}, which no request in the table produces")
            .OrderBy(text => text, StringComparer.Ordinal)
            .ToList();

        Assert.True(control.Count > 40, $"only {control.Count} control responses were declared; the graph read is broken.");
        Assert.True(
            unexercised.Count == 0,
            "Every declared control response has to be reached by a real request, or the committed "
                + "contract promises a body nothing sends.\n\n"
                + string.Join("\n", unexercised)
        );
    }

    /// <summary>
    /// Every control writes the database, so each answers the 503 it declares when the database does not answer: one row
    /// per route that reaches its verb, sent to facades whose every asynchronous call times out.
    /// </summary>
    [Fact]
    public async Task Every_control_answers_503_when_the_database_is_unreachable()
    {
        var (app, client) = await TestDashboardHost.StartAsync(
            options => options.EnableControls = true,
            configureBuilder: UnreachableDatabase.Register
        );
        await using var _ = app;
        var declared = Declarations(app);
        var routes = Table
            .Where(row =>
                row.Method != "GET" && row.Status is not (StatusCodes.Status400BadRequest or StatusCodes.Status415UnsupportedMediaType)
            )
            .GroupBy(row => $"{row.Method} {row.Route}")
            .Select(group => group.First())
            .ToList();
        var failures = new List<string>();
        foreach (var row in routes)
        {
            using var request = Request(row);
            var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            if (response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable)
            {
                failures.Add($"{row.Method} {row.Route}: answered {(int)response.StatusCode}.");
            }
            else if (!declared.Contains(new Declaration(row.Route, row.Method, StatusCodes.Status503ServiceUnavailable, Problem)))
            {
                failures.Add($"{row.Method} {row.Route}: answered 503 without declaring it.");
            }
        }

        Assert.True(routes.Count > 30, $"only {routes.Count} control routes reach their verb; the table lost its families.");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>One declared response: the route, verb, status, and body type the graph promises.</summary>
    private sealed record Declaration(string Route, string Method, int Status, Type Type);

    /// <summary>Every "VERB /route" the host serves under the API prefix whose operation needs the read permission alone.</summary>
    private static HashSet<string> ReadSignatures(WebApplication app) =>
        [
            .. Mapped(app)
                .Where(e => e.Endpoint.Metadata.GetMetadata<ActaOperationAttribute>()?.Permission == ActaPermissions.Read)
                .SelectMany(e => e.Methods.Select(method => $"{method} {e.Route}")),
        ];

    /// <summary>Every "VERB /route" the host serves under the API prefix.</summary>
    private static HashSet<string> Signatures(WebApplication app) =>
        [.. Mapped(app).SelectMany(e => e.Methods.Select(method => $"{method} {e.Route}"))];

    private static HashSet<Declaration> Declarations(WebApplication app) =>
        [
            .. Mapped(app)
                .SelectMany(e =>
                    e.Endpoint.Metadata.OfType<IProducesResponseTypeMetadata>()
                        .Where(m => m.Type is not null)
                        .SelectMany(m => e.Methods.Select(method => new Declaration(e.Route, method, m.StatusCode, m.Type!)))
                ),
        ];

    private static IEnumerable<(string Route, IReadOnlyList<string> Methods, Endpoint Endpoint)> Mapped(WebApplication app) =>
        ((IEndpointRouteBuilder)app)
            .DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith(Prefix, StringComparison.Ordinal) == true)
            .Select(endpoint =>
                (Route: endpoint.RoutePattern.RawText![Prefix.Length..], Methods: Methods(endpoint), Endpoint: (Endpoint)endpoint)
            );

    private static IReadOnlyList<string> Methods(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is { } methods ? [.. methods] : [];

    private static HttpRequestMessage Request(Case row)
    {
        var request = new HttpRequestMessage(new HttpMethod(row.Method), Prefix + row.Path);
        request.Headers.Add(Confirm, "true");
        if (row.MediaType is { } mediaType)
        {
            // The body's own shape is beside the point here: the endpoint refuses on the content type
            // before it reads a byte, which is the branch the row is for.
            request.Content = new StringContent((string)row.Body!, Encoding.UTF8, mediaType);
        }
        else if (row.Body is not null)
        {
            request.Content = JsonContent.Create(row.Body, row.Body.GetType());
        }

        return request;
    }

    /// <summary>
    /// What the wire and the declared type disagree about, or null when they agree. Deserializing is
    /// not enough on its own - a problem document deserializes into a control response as a record of
    /// defaults - so this round-trips through the server's own contract and compares member names:
    /// every member on the wire has to be one the declared type declares. Not the reverse, because
    /// ProblemDetails writes only the members it was given while the source-generated envelopes write
    /// all of theirs; one direction is the property that matters anyway, since it is what makes a body
    /// describable by what the document promised.
    /// </summary>
    private static readonly JsonSerializerOptions VerificationOptions = new(ActaApiJsonContext.Relaxed.Options)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    private static string? Mismatch(string body, Case row)
    {
        var typeInfo = ActaApiResponseJsonContext.Relaxed.GetTypeInfo(row.Declared) ?? ActaApiJsonContext.Relaxed.GetTypeInfo(row.Declared);
        if (typeInfo is null)
        {
            return $"{row.Declared.Name} is not serializable by the API JSON contexts.";
        }

        object? value;
        try
        {
            value = JsonSerializer.Deserialize(body, row.Declared, VerificationOptions);
        }
        catch (JsonException ex)
        {
            return $"the body does not read as {row.Declared.Name}: {ex.Message}. Body: {body}";
        }

        if (value is null)
        {
            return $"the body read as a null {row.Declared.Name}. Body: {body}";
        }

        if (JsonNode.Parse(body) is not JsonObject sent)
        {
            return $"the body is not a JSON object. Body: {body}";
        }

        var declared = Names((JsonObject)JsonNode.Parse(JsonSerializer.Serialize(value, typeInfo))!);
        var onTheWire = Names(sent);
        if (!onTheWire.IsSubsetOf(declared))
        {
            return $"the body carries [{Listed(onTheWire)}] where {row.Declared.Name} carries [{Listed(declared)}]. Body: {body}";
        }

        // A required member has to be on the wire itself, which is why this reads `sent` rather than
        // the round trip above: a handler that stopped writing one leaves the name out of the body,
        // and then deserialization supplies a default for it and reserialization writes the name back,
        // so the comparison above sees a body that is missing nothing. The committed document says
        // what is required, and OpenApiContractTests is what keeps that document accurate.
        var absent = RequiredMembers(row.Declared).Where(member => !sent.ContainsKey(member)).ToList();
        if (absent.Count > 0)
        {
            return $"the body omits [{Listed(absent)}], which {ContractDocument} marks required on {row.Declared.Name}. Body: {body}";
        }

        if (row.Declared == Problem && sent["status"]?.GetValue<int>() != row.Status)
        {
            return $"the problem document reports status '{sent["status"]}', expected {row.Status}.";
        }

        if (row.Action is { } action && sent["action"]?.GetValue<string>() != action)
        {
            return $"action is '{sent["action"]}', expected '{action}'.";
        }

        return row.Version is { } version && sent["version"]?.GetValue<int>() != version
            ? $"version is '{sent["version"]}', expected {version}."
            : null;
    }

    private static HashSet<string> Names(JsonObject node) => [.. node.Select(member => member.Key)];

    private static string Listed(IEnumerable<string> names) => string.Join(", ", names.OrderBy(name => name, StringComparer.Ordinal));

    private const string ContractDocument = "docs/reference/openapi.json";

    /// <summary>
    /// The members the committed contract marks required, by schema name. Read from the file rather
    /// than generated here because that file is the document a client is entitled to, and it cannot
    /// drift from the endpoint graph without OpenApiContractTests failing first.
    /// </summary>
    private static readonly Dictionary<string, string[]> RequiredBySchema = ReadRequiredMembers();

    /// <summary>What the contract requires of one declared response type, empty when it requires nothing.</summary>
    private static IReadOnlyList<string> RequiredMembers(Type declared) =>
        RequiredBySchema.TryGetValue(declared.Name, out var members) ? members : [];

    private static Dictionary<string, string[]> ReadRequiredMembers()
    {
        var file = System.IO.Path.Combine(RepoRoot(), ContractDocument.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var schemas =
            JsonNode.Parse(File.ReadAllText(file))?["components"]?["schemas"] as JsonObject
            ?? throw new InvalidOperationException($"{ContractDocument} declares no component schemas.");

        var required = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (name, schema) in schemas)
        {
            if (schema?["required"] is JsonArray members)
            {
                required[name] = [.. members.Select(member => member!.GetValue<string>())];
            }
        }

        return required;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "Acta.slnx")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("ControlContractTests could not locate Acta.slnx from " + AppContext.BaseDirectory);
    }
}

// Run with Node's built-in test runner (see "npm test").
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { calendarsListSql, jobsListSql, eventsListSql, schedulesListSql } from './copyAsSql.ts';

test('calendarsListSql scopes a namespace with the shared sys families and orders versions together', () => {
  assert.equal(
    calendarsListSql({ namespace: 'Billing', role: 'availability', nameContains: "O'Clock" }),
    "SELECT * FROM acta.calendars_view WHERE namespace_name IN ('billing', 'sys') AND calendar_role = 'availability' AND calendar_name LIKE '%o''clock%' ORDER BY namespace_name, calendar_name, version DESC LIMIT 100;"
  );
  assert.equal(calendarsListSql({}), 'SELECT * FROM acta.calendars_view ORDER BY namespace_name, calendar_name, version DESC LIMIT 100;');
});

test('calendarsListSql filters on the latest version status by keeping each family its newest row', () => {
  assert.equal(
    calendarsListSql({ latestStatus: 'draft' }, { provider: 'sqlite', schema: 'acta' }),
    "SELECT * FROM main.acta_calendars_view WHERE calendar_status = 'draft' AND version = (SELECT MAX(v.version) FROM main.acta_calendars_view v WHERE v.namespace_name = acta_calendars_view.namespace_name AND v.calendar_name = acta_calendars_view.calendar_name) ORDER BY namespace_name, calendar_name, version DESC LIMIT 100;"
  );
  assert.equal(
    calendarsListSql({ latestStatus: 'draft' }, { provider: 'pg', schema: 'acta' }),
    "SELECT * FROM acta.calendars_view WHERE calendar_status = 'draft' AND version = (SELECT MAX(v.version) FROM acta.calendars_view v WHERE v.namespace_name = calendars_view.namespace_name AND v.calendar_name = calendars_view.calendar_name) ORDER BY namespace_name, calendar_name, version DESC LIMIT 100;"
  );
});

test('jobsListSql with no filters selects the whole view, no WHERE clause', () => {
  assert.equal(jobsListSql({}), 'SELECT * FROM acta.jobs_view ORDER BY created_at_utc DESC LIMIT 100;');
});

test('jobsListSql composes filters with AND', () => {
  assert.equal(
    jobsListSql({ namespace: 'billing', status: 'failed', jobName: 'send-invoice' }),
    "SELECT * FROM acta.jobs_view WHERE namespace_name = 'billing' AND job_status = 'failed' AND definition_name = 'send-invoice' ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('jobsListSql emits tenant_name as a quoted literal', () => {
  assert.equal(
    jobsListSql({ tenantName: 'acme-corp' }),
    "SELECT * FROM acta.jobs_view WHERE tenant_name = 'acme-corp' ORDER BY created_at_utc DESC LIMIT 100;"
  );
  assert.equal(jobsListSql({ tenantName: '' }), 'SELECT * FROM acta.jobs_view ORDER BY created_at_utc DESC LIMIT 100;');
});

test('jobsListSql filters the view by lane', () => {
  assert.equal(jobsListSql({ lane: 'customer-42' }), "SELECT * FROM acta.jobs_view WHERE lane_name = 'customer-42' ORDER BY created_at_utc DESC LIMIT 100;");
});

test('the list builders fold names the way the API stores them, and keep keys exact', () => {
  assert.equal(
    jobsListSql({ namespace: 'Billing', jobName: 'Send-Invoice', tenantName: 'ACME', lane: 'Customer-42', correlationKey: 'Run-7' }),
    "SELECT * FROM acta.jobs_view WHERE namespace_name = 'billing' AND definition_name = 'send-invoice' AND correlation_key = 'Run-7' "
      + "AND tenant_name = 'acme' AND lane_name = 'customer-42' ORDER BY created_at_utc DESC LIMIT 100;"
  );
  assert.equal(
    eventsListSql({ namespace: 'Billing' }),
    "SELECT * FROM acta.events_view WHERE namespace_name = 'billing' ORDER BY created_at_utc DESC LIMIT 100;"
  );
  assert.equal(
    eventsListSql({ tenantName: 'ACME' }),
    "SELECT * FROM acta.events_view WHERE tenant_name = 'acme' ORDER BY created_at_utc DESC LIMIT 100;"
  );
  assert.equal(
    schedulesListSql({ namespace: 'Billing', jobName: 'Nightly-Close' }),
    "SELECT * FROM acta.schedules_view WHERE namespace_name = 'billing' AND definition_name = 'nightly-close' ORDER BY next_occurrence_at_utc LIMIT 100;"
  );
});

test('jobsListSql escapes single quotes in interpolated values', () => {
  assert.equal(
    jobsListSql({ correlationKey: 'naro\u010dilo 42' }, { provider: 'mssql', schema: 'acta' }),
    "SELECT TOP 100 * FROM acta.jobs_view WHERE correlation_key = N'naro\u010dilo 42' ORDER BY created_at_utc DESC;"
  );
  assert.equal(
    jobsListSql({ correlationKey: 'naro\u010dilo 42' }),
    "SELECT * FROM acta.jobs_view WHERE correlation_key = 'naro\u010dilo 42' ORDER BY created_at_utc DESC LIMIT 100;"
  );
  assert.equal(
    jobsListSql({ correlationKey: "o'brien" }),
    "SELECT * FROM acta.jobs_view WHERE correlation_key = 'o''brien' ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('jobsListSql ignores blank and whitespace-only filter values', () => {
  assert.equal(
    jobsListSql({ namespace: '   ', status: '', jobName: '  ops  ' }),
    "SELECT * FROM acta.jobs_view WHERE definition_name = 'ops' ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('eventsListSql filters code families through the decoded columns and a time range', () => {
  // The "to" bound is strictly exclusive to match every provider's ListEvents.sql (`created_at_utc < to`).
  assert.equal(
    eventsListSql({
      namespace: 'billing',
      eventCode: 'job.cancelled',
      entity: 'job',
      createdFromUtc: '2026-07-01T00:00:00.000Z',
      createdToUtc: '2026-07-22T00:00:00.000Z'
    }),
    "SELECT * FROM acta.events_view WHERE namespace_name = 'billing' AND event = 'job.cancelled' AND entity = 'job' AND created_at_utc >= '2026-07-01T00:00:00.000Z' AND created_at_utc < '2026-07-22T00:00:00.000Z' ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('eventsListSql finds a job\'s events through jobs_view by the stored uuid, in the configured schema', () => {
  assert.equal(
    eventsListSql({ jobRef: 'job_019f9b3509487d1b911f2020158384a3' }, { provider: 'pg', schema: 'ops' }),
    "SELECT * FROM ops.events_view WHERE entity = 'job' AND entity_id = (SELECT job_id FROM ops.jobs_view WHERE job_ref = '019f9b35-0948-7d1b-911f-2020158384a3') ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('eventsListSql lowercases an uppercase-hex job ref into the dashed uuid', () => {
  assert.equal(
    eventsListSql({ jobRef: 'job_019F9B3509487D1B911F2020158384A3' }, { provider: 'mssql', schema: 'acta' }),
    "SELECT TOP 100 * FROM acta.events_view WHERE entity = 'job' AND entity_id = (SELECT job_id FROM acta.jobs_view WHERE job_ref = '019f9b35-0948-7d1b-911f-2020158384a3') ORDER BY created_at_utc DESC;"
  );
});

test('eventsListSql finds an addressed job ref by its bare uuid, as it finds the bare ref', () => {
  const bare = 'job_019f9b3509487d1b911f2020158384a3';
  for (const provider of ['pg', 'mssql', 'sqlite']) {
    assert.equal(eventsListSql({ jobRef: bare + '@eu' }, { provider }), eventsListSql({ jobRef: bare }, { provider }));
  }
  assert.match(eventsListSql({ jobRef: bare + '@eu' }), /job_ref = '019f9b35-0948-7d1b-911f-2020158384a3'\)/);
});

test('eventsListSql keeps anything that is not a job ref as an escaped literal', () => {
  assert.equal(
    eventsListSql({ jobRef: "x' OR '1'='1" }),
    "SELECT * FROM acta.events_view WHERE entity = 'job' AND entity_id = (SELECT job_id FROM acta.jobs_view WHERE job_ref = 'x'' OR ''1''=''1') ORDER BY created_at_utc DESC LIMIT 100;"
  );
});

test('jobsListSql emits the SQL Server TOP form with no LIMIT', () => {
  assert.equal(
    jobsListSql({ status: 'failed' }, { provider: 'mssql', schema: 'acta' }),
    "SELECT TOP 100 * FROM acta.jobs_view WHERE job_status = 'failed' ORDER BY created_at_utc DESC;"
  );
});

test('jobsListSql emits the LIMIT form for pg', () => {
  assert.equal(
    jobsListSql({}, { provider: 'pg', schema: 'acta' }),
    'SELECT * FROM acta.jobs_view ORDER BY created_at_utc DESC LIMIT 100;'
  );
});

test('jobsListSql qualifies the view with the configured schema (sqlite: the prefix of its name in main)', () => {
  assert.equal(
    jobsListSql({}, { provider: 'sqlite', schema: 'acta' }),
    'SELECT * FROM main.acta_jobs_view ORDER BY created_at_utc DESC LIMIT 100;'
  );
  assert.equal(
    jobsListSql({}, { provider: 'sqlite', schema: 'billing' }),
    'SELECT * FROM main.billing_jobs_view ORDER BY created_at_utc DESC LIMIT 100;'
  );
  assert.equal(
    jobsListSql({}, { provider: 'pg', schema: 'ops' }),
    'SELECT * FROM ops.jobs_view ORDER BY created_at_utc DESC LIMIT 100;'
  );
});

test('eventsListSql emits the SQL Server TOP form and the exclusive "to" bound', () => {
  assert.equal(
    eventsListSql(
      { namespace: 'billing', createdToUtc: '2026-07-22T00:00:00.000Z' },
      { provider: 'mssql', schema: 'acta' }
    ),
    "SELECT TOP 100 * FROM acta.events_view WHERE namespace_name = 'billing' AND created_at_utc < '2026-07-22T00:00:00.000Z' ORDER BY created_at_utc DESC;"
  );
});

test('schedulesListSql emits the SQL Server TOP form with no LIMIT', () => {
  assert.equal(
    schedulesListSql({ liveOnly: true }, { provider: 'mssql', schema: 'acta' }),
    "SELECT TOP 100 * FROM acta.schedules_view WHERE schedule_status <> 'orphaned' AND next_occurrence_at_utc IS NOT NULL ORDER BY next_occurrence_at_utc;"
  );
});

test('eventsListSql with no filters selects the whole view', () => {
  assert.equal(eventsListSql({}), 'SELECT * FROM acta.events_view ORDER BY created_at_utc DESC LIMIT 100;');
});

test('schedulesListSql maps live-only to the not-orphaned, upcoming predicate (no interpolated value)', () => {
  assert.equal(
    schedulesListSql({ namespace: 'billing', jobName: 'nightly-close', liveOnly: true }),
    "SELECT * FROM acta.schedules_view WHERE namespace_name = 'billing' AND definition_name = 'nightly-close' AND schedule_status <> 'orphaned' AND next_occurrence_at_utc IS NOT NULL ORDER BY next_occurrence_at_utc LIMIT 100;"
  );
});

test('schedulesListSql omits the live-only predicate when live-only is off', () => {
  assert.equal(
    schedulesListSql({ liveOnly: false }),
    'SELECT * FROM acta.schedules_view ORDER BY next_occurrence_at_utc LIMIT 100;'
  );
});

test('schedulesListSql filters by schedule_origin when origin is set', () => {
  assert.equal(
    schedulesListSql({ namespace: 'billing', origin: 'dynamic', liveOnly: false }),
    "SELECT * FROM acta.schedules_view WHERE namespace_name = 'billing' AND schedule_origin = 'dynamic' ORDER BY next_occurrence_at_utc LIMIT 100;"
  );
});

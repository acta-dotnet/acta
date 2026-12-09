// Frontend-only "Copy SQL" builder for the jobs, events, schedules, and calendars lists. It renders the
// filters currently applied on a list route as a SELECT against the curated operator views (jobs_view /
// events_view / schedules_view / calendars_view, qualified by the configured schema), the stable read
// surface operators keep queries against. Interpolated string values are single-quote escaped, and on SQL Server a
// value outside ASCII, which only a key holds, is an N'...' literal so the server does not narrow it; the code
// filters go through the decoded text columns (event / entity / job_status), which is what the kebab-case
// filter values the dashboard carries actually match (the raw *_code columns are the undecoded numeric
// codes). Names (namespace_name, definition_name, tenant_name, lane_name) are stored lowercase and the API
// folds their filters, so the copy folds them the same way.

import { parseRef } from './refs.ts';

const ROW_LIMIT = 100;

// The SQL flavor the emitted statement targets. Provider and schema come from the /capabilities read;
// both default to a pg-shaped statement in the `acta` schema so a Copy fired before capabilities loads,
// or on a host with no database of its own, still yields a runnable starting point. PostgreSQL and SQL Server qualify a view with the schema,
// `acta.jobs_view`; SQLite has no schemas, so there the schema is the prefix of the view's own name in
// the main database, `main.acta_jobs_view`. The row-cap syntax differs too (SQL Server has no LIMIT).
export interface SqlDialect {
  provider?: string | null;
  schema?: string | null;
}

// A view's own name, which a column reference names it by: the prefixed name on SQLite.
function viewName(dialect: SqlDialect, view: string): string {
  return dialect.provider === 'sqlite' ? `${dialect.schema ?? 'acta'}_${view}` : view;
}

// The name a statement gives a view, as SchemaQualifier renders it on the server.
function qualifiedView(dialect: SqlDialect, view: string): string {
  return dialect.provider === 'sqlite' ? `main.${viewName(dialect, view)}` : `${dialect.schema ?? 'acta'}.${view}`;
}

// The button is icon-only, so this hint carries the whole feature: what it copies.
export const COPY_SQL_TITLE =
  'Copy these filters as SQL against the operator views.';

type Predicate = { column: string; op: string; value: string } | { raw: string };

// Single-quote escape a string literal. Every predicate the builder emits compares a text column (or
// a uuid column, which every provider accepts a quoted literal for), so there is no numeric form.
function sqlLiteral(value: string, dialect?: SqlDialect): string {
  const unicode = dialect?.provider === 'mssql' && /[^\x00-\x7f]/.test(value);
  return `${unicode ? 'N' : ''}'${value.replace(/'/g, "''")}'`;
}

// A public job ref, bare or addressed, carries the uuid's 32 hex digits, but jobs_view.job_ref is the stored uuid:
// PostgreSQL's uuid and SQL Server's uniqueidentifier read the dashed 8-4-4-4-12 form, and SQLite stores that form as
// lowercase text. Anything that is not a job ref stays as typed.
function storedJobRef(ref: string): string {
  const parsed = parseRef(ref);
  if (parsed?.kind !== 'job') return ref;
  const hex = parsed.hex.toLowerCase();
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

function select(dialect: SqlDialect, view: string, predicates: Predicate[], orderBy: string): string {
  const where =
    predicates.length === 0
      ? ''
      : ' WHERE ' +
        predicates.map((p) => ('raw' in p ? p.raw : `${p.column} ${p.op} ${sqlLiteral(p.value, dialect)}`)).join(' AND ');
  const from = qualifiedView(dialect, view);
  // SQL Server has no trailing LIMIT; the row cap rides in the projection as TOP. pg / sqlite / unknown
  // all take LIMIT.
  return dialect.provider === 'mssql'
    ? `SELECT TOP ${ROW_LIMIT} * FROM ${from}${where} ORDER BY ${orderBy};`
    : `SELECT * FROM ${from}${where} ORDER BY ${orderBy} LIMIT ${ROW_LIMIT};`;
}

function text(value: string | null | undefined): string {
  return (value ?? '').trim();
}

function name(value: string | null | undefined): string {
  return text(value).toLowerCase();
}

export interface JobsSqlFilters {
  namespace?: string;
  status?: string;
  jobName?: string;
  correlationKey?: string;
  tenantName?: string;
  lane?: string;
}

export function jobsListSql(filters: JobsSqlFilters, dialect: SqlDialect = {}): string {
  const predicates: Predicate[] = [];
  if (text(filters.namespace)) predicates.push({ column: 'namespace_name', op: '=', value: name(filters.namespace) });
  if (text(filters.status)) predicates.push({ column: 'job_status', op: '=', value: text(filters.status) });
  if (text(filters.jobName)) predicates.push({ column: 'definition_name', op: '=', value: name(filters.jobName) });
  if (text(filters.correlationKey))
    predicates.push({ column: 'correlation_key', op: '=', value: text(filters.correlationKey) });
  if (text(filters.tenantName)) predicates.push({ column: 'tenant_name', op: '=', value: name(filters.tenantName) });
  if (text(filters.lane)) predicates.push({ column: 'lane_name', op: '=', value: name(filters.lane) });
  return select(dialect, 'jobs_view', predicates, 'created_at_utc DESC');
}

export interface EventsSqlFilters {
  namespace?: string;
  eventCode?: string;
  entity?: string;
  jobRef?: string;
  tenantName?: string;
  createdFromUtc?: string;
  createdToUtc?: string;
}

export function eventsListSql(filters: EventsSqlFilters, dialect: SqlDialect = {}): string {
  const predicates: Predicate[] = [];
  if (text(filters.namespace)) predicates.push({ column: 'namespace_name', op: '=', value: name(filters.namespace) });
  if (text(filters.eventCode)) predicates.push({ column: 'event', op: '=', value: text(filters.eventCode) });
  if (text(filters.entity)) predicates.push({ column: 'entity', op: '=', value: text(filters.entity) });
  // events_view stores no job ref: a job's events are the job subject's, its id looked up by ref.
  if (text(filters.jobRef)) {
    predicates.push({
      raw: `entity = 'job' AND entity_id = (SELECT job_id FROM ${qualifiedView(dialect, 'jobs_view')} WHERE job_ref = ${sqlLiteral(storedJobRef(text(filters.jobRef)))})`
    });
  }
  if (text(filters.tenantName)) predicates.push({ column: 'tenant_name', op: '=', value: name(filters.tenantName) });
  if (text(filters.createdFromUtc))
    predicates.push({ column: 'created_at_utc', op: '>=', value: text(filters.createdFromUtc) });
  // Exclusive upper bound to match every provider's ListEvents.sql (`created_at_utc < to`); a `<=`
  // here would copy back rows the grid excluded.
  if (text(filters.createdToUtc))
    predicates.push({ column: 'created_at_utc', op: '<', value: text(filters.createdToUtc) });
  return select(dialect, 'events_view', predicates, 'created_at_utc DESC');
}

export interface SchedulesSqlFilters {
  namespace?: string;
  jobName?: string;
  liveOnly?: boolean;
  origin?: string;
}

export interface CalendarsSqlFilters {
  namespace?: string | null;
  role?: string | null;
  nameContains?: string | null;
  latestStatus?: string | null;
}

// calendars_view is one row per version; the dashboard's family list folds them, so the copy orders a
// family's versions together, newest first. A namespace scope shows the shared `sys` families beside its own.
// The status filter is on a family's latest version, so it keeps that one row of each family.
export function calendarsListSql(filters: CalendarsSqlFilters, dialect: SqlDialect = {}): string {
  const predicates: Predicate[] = [];
  if (text(filters.namespace)) predicates.push({ raw: `namespace_name IN (${sqlLiteral(name(filters.namespace))}, 'sys')` });
  if (text(filters.role)) predicates.push({ column: 'calendar_role', op: '=', value: text(filters.role) });
  if (text(filters.nameContains)) predicates.push({ raw: `calendar_name LIKE ${sqlLiteral('%' + name(filters.nameContains) + '%')}` });
  if (text(filters.latestStatus)) {
    const outer = viewName(dialect, 'calendars_view');
    predicates.push({ column: 'calendar_status', op: '=', value: text(filters.latestStatus) });
    predicates.push({
      raw: `version = (SELECT MAX(v.version) FROM ${qualifiedView(dialect, 'calendars_view')} v WHERE v.namespace_name = ${outer}.namespace_name AND v.calendar_name = ${outer}.calendar_name)`
    });
  }
  return select(dialect, 'calendars_view', predicates, 'namespace_name, calendar_name, version DESC');
}

export function schedulesListSql(filters: SchedulesSqlFilters, dialect: SqlDialect = {}): string {
  const predicates: Predicate[] = [];
  if (text(filters.namespace)) predicates.push({ column: 'namespace_name', op: '=', value: name(filters.namespace) });
  if (text(filters.jobName)) predicates.push({ column: 'definition_name', op: '=', value: name(filters.jobName) });
  if (text(filters.origin)) predicates.push({ column: 'schedule_origin', op: '=', value: text(filters.origin) });
  // "Live only" is the list's default: schedules with an upcoming occurrence that are not orphaned.
  if (filters.liveOnly) predicates.push({ raw: "schedule_status <> 'orphaned' AND next_occurrence_at_utc IS NOT NULL" });
  return select(dialect, 'schedules_view', predicates, 'next_occurrence_at_utc');
}

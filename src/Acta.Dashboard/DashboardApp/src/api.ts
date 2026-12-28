import { writable } from 'svelte/store';
import { advanceNow } from './time.ts';
import { RawJson, stringifyBody } from './lib/rawJson.ts';
import { pageLedger } from './ledger.ts';
import type { JobDetail, JobExplanation, JobLineage, JobWorker } from './routes/job-detail/types.ts';

export const online = writable(true);

// Counts the 403s of calls other than the capabilities read, so the caller's permissions are read again after one; the
// capabilities read's own 403 never counts, so a revoked read cannot loop.
export const permissionRefused = writable(0);

// Set by the first 401: the host's sign-in no longer covers this page. From then every call fails here, without a
// request, until the page reloads and the host's scheme challenges it.
export const sessionExpired = writable(false);
let expired = false;

export function resetSessionForTests(): void {
  expired = false;
  sessionExpired.set(false);
}

export class ApiError extends Error {
  readonly status: number;
  readonly title: string | null;
  readonly detail: string | null;
  readonly traceId: string | null;
  readonly reasonCode: string | null;

  constructor(
    status: number,
    title: string | null,
    detail: string | null,
    traceId: string | null,
    reasonCode: string | null = null
  ) {
    // A not-found title names what is missing and its detail says what may have happened, so a 404 reads both.
    super(status === 404 && title && detail ? `${title} ${detail}` : detail ?? title ?? `HTTP ${status}`);
    this.name = 'ApiError';
    this.status = status;
    this.title = title;
    this.detail = detail;
    this.traceId = traceId;
    this.reasonCode = reasonCode;
  }
}

interface ProblemDetails {
  title?: unknown;
  detail?: unknown;
  traceId?: unknown;
  reasonCode?: unknown;
}

interface RequestOptions {
  path: string;
  method?: 'GET' | 'POST' | 'PUT' | 'DELETE';
  query?: Record<string, unknown>;
  body?: unknown;
  headers?: Record<string, string>;
  signal?: AbortSignal;
  acceptedStatuses?: readonly number[];
  /** The ledger the request names: the page's unless given; null names none, as the routes about the host take it. */
  ledger?: string | null;
}

function isAbortError(error: unknown): boolean {
  return typeof error === 'object' && error !== null && 'name' in error && error.name === 'AbortError';
}

function problemValue(value: unknown, key: keyof ProblemDetails): string | null {
  if (!value || typeof value !== 'object') return null;
  const field = (value as ProblemDetails)[key];
  return typeof field === 'string' ? field : null;
}

interface ParsedJson {
  body: unknown | null;
  valid: boolean;
}

async function parseJson(response: Response): Promise<ParsedJson> {
  const text = await response.text();
  if (!text) return { body: null, valid: false };
  try {
    return { body: JSON.parse(text) as unknown, valid: true };
  } catch {
    return { body: null, valid: false };
  }
}

function apiUrl(path: string, query: Record<string, unknown> = {}): URL {
  // The version segment is Acta's, fixed against the mount: MapActa serves {mount}/api/v1/...
  const url = new URL('api/v1/' + path.replace(/^\/+/, ''), document.baseURI);
  for (const [key, value] of Object.entries(query)) {
    if (Array.isArray(value)) {
      // Repeated query params (e.g. tag filters): one entry per non-blank member.
      for (const member of value) {
        if (member !== undefined && member !== null && member !== '') url.searchParams.append(key, String(member));
      }
    } else if (value !== undefined && value !== null && value !== '') {
      url.searchParams.set(key, String(value));
    }
  }
  return url;
}

function sessionError(): ApiError {
  return new ApiError(401, 'Your session has ended.', 'Reload to sign in again.', null);
}

// The header that names the ledger a request is for. On a response it means the host relayed the answer from that
// ledger, so a fault it carries is that ledger's and not the host's.
const LEDGER_HEADER = 'X-Acta-Ledger';

/** The ledger an answer was relayed from; null when the host answered itself. */
function relayedFrom(response: Response): string | null {
  return response.headers.get(LEDGER_HEADER);
}

// The statuses that send a browser elsewhere. The API answers none of them.
const REDIRECT_STATUSES = [301, 302, 303, 307, 308];

// The one door to the network. A network failure marks the dashboard offline; any answer marks it online again. A
// 401 of the host's own ends the session; one relayed from a ledger is that ledger's refusal, and the session stands.
// A redirect ends it too: it is the host's own sign-in sending a lapsed session to its sign-in page, so no redirect
// is followed, and the page that would answer is never read as data.
async function send(url: URL, init: RequestInit, ledger: string | null = pageLedger()): Promise<Response> {
  if (expired) throw sessionError();
  let response: Response;
  try {
    const headers = ledger === null ? init.headers : { ...(init.headers as Record<string, string>), [LEDGER_HEADER]: ledger };
    response = await fetch(url, { ...init, headers, redirect: 'manual' });
  } catch (error) {
    if (!isAbortError(error)) online.set(false);
    throw error;
  }

  online.set(true);
  advanceNow();
  const redirected = response.type === 'opaqueredirect' || REDIRECT_STATUSES.includes(response.status);
  if (redirected || (response.status === 401 && relayedFrom(response) === null)) {
    expired = true;
    sessionExpired.set(true);
  }
  if (redirected) throw sessionError();
  return response;
}

// A 401 as its caller sees it: the host's own ended the session, a ledger's is that ledger refusing the sign-in.
function unauthorized(response: Response): ApiError {
  const ledger = relayedFrom(response);
  return ledger === null
    ? sessionError()
    : new ApiError(401, 'Sign-in refused.', `Ledger '${ledger}' did not accept this sign-in.`, null);
}

async function request<T>(options: RequestOptions): Promise<{ response: Response; body: T | null }> {
  const headers: Record<string, string> = { Accept: 'application/json', ...options.headers };
  const serializedBody = options.body === undefined ? undefined : stringifyBody(options.body);
  if (serializedBody !== undefined) headers['Content-Type'] = 'application/json';

  const response = await send(
    apiUrl(options.path, options.query),
    { method: options.method ?? 'GET', headers, body: serializedBody, signal: options.signal },
    options.ledger
  );
  const parsed = await parseJson(response);
  const accepted = response.ok || options.acceptedStatuses?.includes(response.status) === true;
  if (response.status === 401) throw unauthorized(response);
  // A refusal on the page's own ledger may mean a grant was withdrawn, and the shell reads capabilities again. One
  // from another ledger, as Global overview may meet on each poll, says nothing about this page's.
  if (response.status === 403 && options.path !== 'capabilities' && options.ledger === undefined) permissionRefused.update((n) => n + 1);
  if (!accepted) {
    throw new ApiError(
      response.status,
      problemValue(parsed.body, 'title'),
      problemValue(parsed.body, 'detail'),
      problemValue(parsed.body, 'traceId'),
      problemValue(parsed.body, 'reasonCode')
    );
  }

  // Every successful dashboard endpoint has a JSON response contract. Accepted error statuses may
  // still use an empty or non-JSON proxy response so their caller can provide its typed fallback.
  if (response.ok && (!parsed.valid || parsed.body === null)) {
    throw new ApiError(response.status, 'Invalid response.', 'Expected a JSON response body.', null);
  }

  return { response, body: parsed.body as T | null };
}

export interface Paged<T> {
  items: T[];
  nextCursor: string | null;
  hasMore: boolean;
  totalCount: number | null;
}

// One event, as every events read returns it (the /events feed, a job's timeline, a definition's
// trail). The subject is the kebab `entity` plus its internal `entityId`, and
// `subject`, its public identity (a ref, a name, or a namespace/name path), null once the subject's row is gone.
// Both ids are decimal strings, since a 64-bit id passes what a number holds exactly: order them with
// compareEventIds. `message` is human text only, `actor` is who performed an operator action (null for what the
// engine or a worker did), and `detailsText` is the details payload decoded to text, usually a small JSON object
// of machine-readable text facts: read it with eventFacts.
export interface EventItem {
  eventId: string;
  eventCode: string;
  createdAtUtc: string;
  jobNamespace: string;
  entity: string;
  entityId: string;
  subject: string | null;
  jobName: string | null;
  jobRef: string | null;
  lineageRootJobRef: string | null;
  tenantName: string | null;
  workerRef: string | null;
  executionNumber: number | null;
  durationMs: number | null;
  message: string | null;
  actor: string | null;
  detailsText: string | null;
}

// Orders two event ids as the numbers they spell: a shorter id is the smaller, since an id has no leading zero.
export function compareEventIds(a: string, b: string): number {
  return a.length - b.length || (a < b ? -1 : a > b ? 1 : 0);
}

export async function api<T>(
  path: string,
  query: Record<string, unknown> = {},
  options: { signal?: AbortSignal; ledger?: string | null } = {}
): Promise<T> {
  const { body } = await request<T>({ path, query, signal: options.signal, ledger: options.ledger });
  return body as T;
}

// Confirmation header the dashboard sends on every control, which confirms it (value is always the literal
// string 'true'; see GetCapabilitiesResponse.ConfirmationHeader). It is the host's own: the host checks a control
// before it sends it on, and sends the header with it. Defaults to the backend's own default
// so a control request fired before capabilities loads still matches an unconfigured server;
// fetchCapabilities() below keeps this in sync with the live value, the same "module state kept in
// sync by a fetch" pattern the `online` store above uses.
let confirmationHeaderName = 'X-Acta-Control';

function controlHeaders(): Record<string, string> {
  return { [confirmationHeaderName]: 'true' };
}

export interface Capabilities {
  controlsEnabled: boolean;
  // Both are null on a host with no database of its own.
  provider: string | null;
  schema: string | null;
  confirmationHeader: string;
  // The permissions this caller holds: acta.read, acta.enqueue, acta.control, acta.admin.
  permissions: string[];
  // The ledger that answered; null on a host with no database of its own.
  ledger: { ledgerName: string | null; displayName: string | null; description: string | null } | null;
}

// What the page's ledger answers, through the host. A control passes two checks, the host's and then the ledger's,
// so it shows only where both have controls on and both grant its permission, and the confirmation header it carries
// is the host's.
export async function fetchCapabilities(options: { signal?: AbortSignal } = {}): Promise<Capabilities> {
  const host = await api<Capabilities>('capabilities', {}, { ...options, ledger: null });
  confirmationHeaderName = host.confirmationHeader;
  const ledger = pageLedger();
  if (ledger === null || host.ledger?.ledgerName === ledger) return host;
  const there = await api<Capabilities>('capabilities', {}, options);
  return {
    ...there,
    controlsEnabled: host.controlsEnabled && there.controlsEnabled,
    permissions: there.permissions.filter((permission) => host.permissions.includes(permission)),
    confirmationHeader: host.confirmationHeader
  };
}

export async function controlRequest<TResult extends { action: string }>(
  path: string,
  body: unknown,
  notFound: TResult,
  method: 'POST' | 'PUT' | 'DELETE' = 'POST',
  versionConflict?: TResult,
  query?: Record<string, unknown>
): Promise<TResult> {
  const { response, body: parsed } = await request<unknown>({
    path,
    query,
    method,
    body,
    headers: controlHeaders(),
    acceptedStatuses: [404, 409, 422]
  });

  // request() has already thrown on every status but a success, 404, 409, and 422.
  if (parsed && typeof parsed === 'object' && 'action' in (parsed as object)) {
    return parsed as TResult;
  }
  if (response.status === 404) return notFound;
  if (response.status === 409 && versionConflict) return versionConflict;

  throw new ApiError(
    response.status,
    problemValue(parsed, 'title'),
    problemValue(parsed, 'detail'),
    problemValue(parsed, 'traceId'),
    problemValue(parsed, 'reasonCode')
  );
}

export type ControlAction = 'applied' | 'not-found' | 'rejected' | 'accepted' | 'version-conflict' | 'already-in-state';

// The job-control verbs (pause/resume/restart/cancel/reschedule/reprioritize) return this
// shape at `jobs/{jobRef}/{action}`; JobControls.svelte drives them all through useControlMutation
// (api.ts's controlRequest, via useControlMutation.ts) rather than a per-verb fetch function. Of these and
// the input update, only the input update, the restart, and the cancel a Cancelled job offers for its descendants
// send expectedVersion, so only they meet 'version-conflict' here.
export interface JobControlResponse {
  // Why a signal raise or clear was refused; null for every other verb and outcome.
  reason?: string | null;
  action: ControlAction;
  status: string | null;
}

// Alert-control POST response (acknowledge/resolve, at alerts/{alertRef}/{action}). AlertsList and
// AlertDetail drive both through useControlMutation. Unlike JobControlResponse's action, this action
// is only ever 'applied' or 'not-found' - acknowledge/resolve are idempotent, so the backend never rejects.
export interface AlertControlResponse {
  action: ControlAction;
}

// GET /alerts/{alertRef}: the single-alert read behind the alert detail screen. Same fields the list
// row carries; the numeric alert id never reaches the wire.
export interface AlertDetailView {
  alertRef: string;
  jobNamespace: string;
  jobRef: string | null;
  severity: string;
  kind: string;
  title: string;
  message: string;
  channelName: string;
  occurrenceCount: number;
  resolvedAtUtc: string | null;
  deliveryStatus: string;
  retryCount: number;
  retryAfterUtc: string | null;
  createdAtUtc: string;
  modifiedAtUtc: string;
  acknowledgedAtUtc: string | null;
  deduplicationKey: string | null;
}

export interface TenantListItem {
  tenantName: string;
  displayName: string | null;
  description: string | null;
  status: string;
  createdAtUtc: string;
  modifiedAtUtc: string;
  version: number;
}

// Admin controls use a distinct action set from job controls and can return optimistic conflicts.
// No message field (the frontend synthesizes its
// own operator-facing text from `action`); `already-in-state` is a successful idempotent no-op, not
// a rejection. All four come back from the server as this body: applied and already-in-state at 200,
// not-found at 404, version-conflict at 409 carrying the row's current `version`, so a retry needs no
// re-read. useControlMutation's notFound/versionConflict fallbacks only cover a body that arrives
// without an `action` at all.
export type AdminControlAction = 'applied' | 'not-found' | 'already-in-state' | 'version-conflict';

export interface AdminControlResult {
  action: AdminControlAction;
  version: number | null;
}

// A tag write answers applied at 200 or not-found at 404, with no version: a tag set is not a versioned record.
export interface TagMutationResponse {
  action: 'applied' | 'not-found';
}

export interface NamespaceListItem {
  jobNamespace: string;
  status: string;
  ownerTeam: string | null;
  description: string | null;
  // The app version a deploy step last recorded in the namespace; null while only a development start has written it.
  deploymentVersion: string | null;
  version: number;
}

// GET /namespaces/{jobNamespace}: one namespace, the fields its list row carries, or null when the
// namespace does not exist (the route's 404).
export async function getNamespace(
  jobNamespace: string,
  options: { signal?: AbortSignal } = {}
): Promise<NamespaceListItem | null> {
  try {
    return await api<NamespaceListItem>(`namespaces/${encodeURIComponent(jobNamespace)}`, {}, options);
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null;
    throw error;
  }
}

export interface RegisterTenantResponse {
  tenantName: string;
  action: 'applied' | 'already-in-state';
}

// Tenant register POST. Insert-or-return-existing: a new tenant is created active and answers applied, an
// existing one is returned untouched and answers already-in-state (suspend/resume own status changes). Returns
// the canonical tenant name; a 400/404 (bad name, or controls disabled) throws with the problem detail.
export async function registerTenant(
  tenantName: string,
  displayName?: string | null,
  description?: string | null
): Promise<RegisterTenantResponse> {
  const { response, body } = await request<RegisterTenantResponse>({
    path: 'tenants',
    method: 'POST',
    headers: controlHeaders(),
    body: {
      tenantName: tenantName.trim(),
      displayName: displayName?.trim() || null,
      description: description?.trim() || null
    }
  });

  if (response.ok && body && typeof body === 'object' && 'tenantName' in (body as object)) {
    return body;
  }

  throw new ApiError(response.status, 'Invalid response.', null, null);
}

export interface DefinitionControlResponse {
  action: ControlAction;
}

// A definition's operator overrides, as GET /definitions/{ns}/{name} answers them in `overrides` and the
// PUT below takes them: every member present, null where there is no override.
export interface DefinitionPolicyOverrides {
  priority: string | null;
  maxAttempts: number | null;
  concurrencyLimit: number | null;
  rateLimit: string | null;
  backoff: string | null;
  executionTimeoutSeconds: number | null;
  deadlineSeconds: number | null;
  deadlineBehavior: string | null;
  retentionSeconds: number | null;
  eventRecording: string | null;
  alertProfile: string | null;
  alertChannelName: string | null;
  runbookUrl: string | null;
  displayName: string | null;
  description: string | null;
}

// PUT a definition's operator overrides, addressed by its natural key. The body carries the
// expectedVersion CAS token, the full override set that replaces the current one (null = clear; the
// server refuses a member left out with a 400), and a note. Applied (200), version-conflict (409), and
// not-found (404) all return a DefinitionControlResponse; anything else throws.
export async function updateDefinitionOverrides(
  jobNamespace: string,
  jobName: string,
  expectedVersion: number,
  overrides: DefinitionPolicyOverrides,
  note?: string
): Promise<DefinitionControlResponse> {
  return controlRequest<DefinitionControlResponse>(
    `definitions/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}/overrides`,
    { expectedVersion, overrides, reasonMessage: note?.trim() || null },
    { action: 'not-found' },
    'PUT'
  );
}

// POST a definition retire, addressed by its natural key. The body carries the expectedVersion CAS
// token and a note; the verb cancels the definition's parked jobs server-side. Applied (200),
// version-conflict (409), and not-found (404) all return a DefinitionControlResponse.
export async function retireDefinition(
  jobNamespace: string,
  jobName: string,
  expectedVersion: number,
  note?: string
): Promise<DefinitionControlResponse> {
  return controlRequest<DefinitionControlResponse>(
    `definitions/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}/retire`,
    { expectedVersion, reasonMessage: note?.trim() || null },
    { action: 'not-found' }
  );
}

// GET definitions/{ns}/{name}/performance: how long the definition's recorded executions took over a range and how
// many failed. Durations are whole milliseconds cut to two significant figures. When `executionsHasMore` is set the
// read counted only the newest executions, back to `oldestAtUtc`, and an interval that starts at or before it was cut
// short or not read, which its counts do not say.
export interface DefinitionPerformance {
  fromUtc: string;
  toUtc: string;
  intervalSeconds: number;
  executionsHasMore: boolean;
  oldestAtUtc: string | null;
  succeeded: DefinitionPerformanceExecutions;
  failed: DefinitionPerformanceExecutions;
  // From the first bin that holds an execution to the last, empty ones between included; none when nothing was counted.
  succeededBins: DefinitionPerformanceBin[];
  failedBins: DefinitionPerformanceBin[];
  // Every interval of the range, oldest first.
  intervals: DefinitionPerformanceInterval[];
}

// The executions of one outcome; the percentiles are null when none was counted.
export interface DefinitionPerformanceExecutions {
  executionCount: number;
  p50Ms: number | null;
  p95Ms: number | null;
  p99Ms: number | null;
}

// One histogram bin: durations from `fromMs` up to, not including, `toMs`.
export interface DefinitionPerformanceBin {
  fromMs: number;
  toMs: number;
  executionCount: number;
}

export interface DefinitionPerformanceInterval {
  startAtUtc: string;
  succeeded: DefinitionPerformanceExecutions;
  failed: DefinitionPerformanceExecutions;
}

export type ScheduleOrigin = 'declared' | 'dynamic';

export interface ScheduleDetail {
  jobNamespace: string;
  jobName: string;
  jobRef: string | null;
  scheduleName: string;
  expressionKind: string;
  expression: string;
  timeZoneId: string;
  misfireStrategy: string;
  nextOccurrenceAtUtc: string | null;
  nextEvaluationAtUtc: string | null;
  evaluationStatus: string;
  status: string;
  pausedUntilUtc: string | null;
  createdAtUtc: string;
  modifiedAtUtc: string;
  version: number;
  maxOutstanding: number;
  outstandingCount: number;
  fullBehavior: string;
  scheduledDelivery: string;
  expireAfterSeconds: number | null;
  expireAction: string | null;
  availabilityCalendarName: string | null;
  startAtUtc: string | null;
  endBeforeUtc: string | null;
  origin: ScheduleOrigin;
  tenantName: string | null;
  inputFormat: string | null;
  inputText: string | null;
}

export interface ScheduleControlResponse {
  action: ControlAction;
  reason?: string | null;
}

export async function getSchedule(
  jobNamespace: string,
  jobName: string,
  scheduleName: string,
  signal?: AbortSignal
): Promise<ScheduleDetail | null> {
  const path = `schedules/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}/${encodeURIComponent(scheduleName)}`;
  const { response, body } = await request<ScheduleDetail>({ path, signal, acceptedStatuses: [404] });
  return response.status === 404 ? null : body;
}

// Schedule pause/resume/trigger/remove live at schedules/{ns}/{job}/{schedule}[/{action}] and
// return ScheduleControlResponse; ScheduleControls.svelte drives all four through useControlMutation
// (controlRequest, above) rather than a per-verb fetch function.

// Read-only forecast of a schedule's upcoming fire instants (effective expression/timezone plus the
// next N occurrence instants); not a control endpoint, so no confirmation header and always available.
export interface SchedulePreview {
  expression: string;
  timeZoneId: string;
  nextOccurrencesUtc: string[];
}

export async function previewSchedule(
  jobNamespace: string,
  jobName: string,
  scheduleName: string
): Promise<SchedulePreview> {
  return api<SchedulePreview>(`schedules/${jobNamespace}/${jobName}/${scheduleName}/preview`, { limit: 10 });
}

// One calendar family in the GET /calendars page: the Published version (current) and the highest one
// (latest), the shared families of `sys` listed beside a namespace's own. `dependentCount` counts the
// live schedules of active definitions that bind the family, the ones that refuse an archive.
export interface CalendarListItem {
  jobNamespace: string;
  calendarName: string;
  role: string;
  currentVersion: number | null;
  latestVersion: number;
  latestStatus: string;
  publishedAtUtc: string | null;
  modifiedAtUtc: string;
  dependentCount: number;
}

export interface CalendarVersionView {
  version: number;
  status: string;
  contentHash: string;
  createdAtUtc: string;
  publishedAtUtc: string | null;
  modifiedAtUtc: string;
}

// A schedule bound to the family by name, as GET /calendars/{ns}/{name}/dependents lists it: how it binds the
// family (occurrence source or availability filter), its status, and its delivery. A binding resolves
// afresh at every evaluation, so there is no pinned version to show.
export interface CalendarDependent {
  jobNamespace: string;
  jobName: string;
  scheduleName: string;
  binding: string;
  status: string;
  scheduledDelivery: string;
}

// GET /calendars/{ns}/{name}?version=: the family's head: its current and latest versions, and one version's
// status and definition, the stored JSON object (the requested one, else the current, else the latest).
export interface CalendarHeadView {
  jobNamespace: string;
  calendarName: string;
  role: string;
  currentVersion: number | null;
  latestVersion: number;
  shownVersion: number;
  shownStatus: string;
  definition: Record<string, unknown>;
}

// GET /calendars/{ns}/{name}/detail?version=: the head with the first page of its versions (newest first) and
// of the schedules naming the family; each page's totalCount says whether it is the whole set.
export interface CalendarDetailView {
  calendar: CalendarHeadView;
  versions: Paged<CalendarVersionView>;
  dependents: Paged<CalendarDependent>;
}

export interface CalendarWindowView {
  startUtc: string;
  endUtc: string | null;
}

export interface CalendarPreviewSchedule {
  jobNamespace: string;
  jobName: string;
  scheduleName: string;
  binding: string;
  status: string;
  overdue: boolean;
}

// GET /calendars/{ns}/{name}/preview?version=: one version's forecast beside the current version's over
// the same horizon (instants for an occurrence calendar, windows for an availability one), and the bound
// schedules with the overdue flag a Refuse publication rejects on. A read, so always available.
export interface CalendarPreview {
  role: string;
  version: number;
  currentVersion: number | null;
  occurrencesUtc: string[];
  currentOccurrencesUtc: string[];
  windows: CalendarWindowView[];
  currentWindows: CalendarWindowView[];
  // Overdue ones first, capped; the totals count them all.
  schedules: CalendarPreviewSchedule[];
  schedulesTotal: number;
  overdueTotal: number;
}

export async function previewCalendar(
  jobNamespace: string,
  calendarName: string,
  version: number,
  options: { limit?: number; timeZoneId?: string; signal?: AbortSignal } = {}
): Promise<CalendarPreview> {
  return api<CalendarPreview>(
    `calendars/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(calendarName)}/preview`,
    { version, limit: options.limit ?? 10, timeZoneId: options.timeZoneId },
    { signal: options.signal }
  );
}

// POST calendars/{ns}/{name}/drafts: applied (201) with the new version and its content hash, already-in-state
// (200) with the latest version when it holds the same definition, rejected (422) with the compiler's problems,
// or version-conflict / role mismatch (409). The definition is the operator's JSON text, spliced
// into the body verbatim as the `definition` object.
export interface CalendarDraftResponse {
  action: ControlAction | 'already-in-state';
  version: number | null;
  contentHash: string | null;
  problems: string[];
}

export async function saveCalendarDraft(
  jobNamespace: string,
  calendarName: string,
  role: string,
  definition: string,
  expectedLatestVersion: number,
  note?: string
): Promise<CalendarDraftResponse> {
  return controlRequest<CalendarDraftResponse>(
    `calendars/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(calendarName)}/drafts`,
    { role, definition: new RawJson(definition), expectedLatestVersion, reasonMessage: note?.trim() || null },
    { action: 'not-found', version: null, contentHash: null, problems: [] },
    'POST',
    { action: 'version-conflict', version: null, contentHash: null, problems: [] }
  );
}

// POST calendars/{ns}/{name}/publish: applied with the schedules retimed, already-in-state when the candidate
// is the current version, not-found when the candidate is no version of the family, version-conflict when the
// current version moved, rejected with the reason and the schedules holding overdue occurrences (under the
// refuse decision).
export interface CalendarPublishResponse {
  action: ControlAction | 'already-in-state';
  version: number | null;
  retimedSchedules: string[];
  overdueSchedules: string[];
  reason: string | null;
}

export async function publishCalendar(
  jobNamespace: string,
  calendarName: string,
  expectedCurrentVersion: number,
  candidateVersion: number,
  overdueDecision: 'refuse' | 'skip',
  note?: string
): Promise<CalendarPublishResponse> {
  return controlRequest<CalendarPublishResponse>(
    `calendars/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(calendarName)}/publish`,
    { expectedCurrentVersion, candidateVersion, overdueDecision, reasonMessage: note?.trim() || null },
    { action: 'not-found', version: null, retimedSchedules: [], overdueSchedules: [], reason: null },
    'POST',
    { action: 'version-conflict', version: null, retimedSchedules: [], overdueSchedules: [], reason: null }
  );
}

// POST calendars/{ns}/{name}/archive: applied with the version archived, rejected with how many live
// schedules still bind the family, not-found when it has no current version.
export interface CalendarArchiveResponse {
  action: ControlAction;
  version: number | null;
  dependentCount: number;
}

export async function archiveCalendar(
  jobNamespace: string,
  calendarName: string,
  expectedCurrentVersion: number,
  note?: string
): Promise<CalendarArchiveResponse> {
  return controlRequest<CalendarArchiveResponse>(
    `calendars/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(calendarName)}/archive`,
    { expectedCurrentVersion, reasonMessage: note?.trim() || null },
    { action: 'not-found', version: null, dependentCount: 0 },
    'POST',
    { action: 'version-conflict', version: null, dependentCount: 0 }
  );
}

// One schedule bound to a job's recurring slot, as it appears inside the aggregate detail (the same
// shape the /schedules list returns; JobSchedulesPanel reads this subset).
export interface JobScheduleView {
  jobNamespace: string;
  jobName: string;
  scheduleName: string;
  expressionKind: string;
  expression: string;
  timeZoneId: string;
  nextOccurrenceAtUtc: string | null;
  status: string;
  pausedUntilUtc: string | null;
  version: number;
}

// GET /jobs/{jobRef}/detail: the whole job screen in one aggregate so a lightweight job renders from a
// single request. Composed server-side after one job-id resolution. It carries no payload body: the job states
// its input's and result's format and size, a checkpoint its value's, and each body is read from its own route
// (payloadRoutes). An empty schedule/worker set is a null or empty field. The unbounded event history keeps its
// own paged endpoint (JobEventsPanel), so it is not part of this shape.
export interface JobDetailView {
  job: JobDetail;
  // The first page; GET /jobs/{ref}/checkpoints continues it from nextCursor.
  checkpoints: Paged<JobCheckpoint>;
  explain: JobExplanation | null;
  lineage: JobLineage | null;
  schedules: JobScheduleView[];
  // Filter-wide counts: above the array length means this is the first page, not the whole set.
  schedulesTotal: number | null;
  // Effective retry budget from the definition; absent when the definition row is gone.
  maxAttemptsEffective?: number;
  // The type the definition declares the job returns; null when it declares none.
  resultTypeName: string | null;
  workers: JobWorker[] | null;
  workersTotal?: number;
}

// One checkpoint row (variable/signal/timer/progress/child); kind and state are kebab code
// strings. A value is stated by its format id and size, format 0 and no size when there is none, and is read
// from payloadRoutes.checkpointValue. executionNumber is the execution that last wrote the row, null for a write from
// outside one, such as a raised signal.
export interface JobCheckpoint {
  kind: string;
  name: string;
  status: string | null;
  dueAtUtc: string | null;
  valueFormatId: number;
  valueByteLength: number | null;
  createdAtUtc: string;
  modifiedAtUtc: string;
  executionNumber: number | null;
}

// One row of GET /jobs/{jobRef}/steps, which pages a job's steps newest first; status is the kebab StepStatus. An
// ordinary step is written once, when it succeeds: recordedExecutionNumber is that execution and startedExecutionNumber
// is null. A step whose start is stored (at-most-once, or recordStart) is written when it starts:
// startedExecutionNumber is that execution and never changes, and recordedExecutionNumber, the one that recorded its
// outcome, is null while it is pending. idempotencyKey is the dashed UUID the step's body is handed for its outside
// effect.
export interface JobStepItem {
  name: string;
  status: string;
  failureMessage: string | null;
  createdAtUtc: string;
  modifiedAtUtc: string;
  startedExecutionNumber: number | null;
  recordedExecutionNumber: number | null;
  idempotencyKey: string;
}

// GET /definitions/{ns}/{name}/input-template: the compile-time shape of a job's input. `templateJson`
// is the skeleton as JSON text, null when the input is not json-formatted. A job with no definition
// stored in the namespace is a 404, which getDefinitionInputTemplate() below answers as null.
export interface DefinitionInputTemplate {
  inputTypeName: string;
  inputFormatName: string;
  templateJson: string | null;
}

// The input template, or null when no definition of that name is stored in the namespace: the form then
// keeps its empty editor.
export async function getDefinitionInputTemplate(
  jobNamespace: string,
  jobName: string,
  options: { signal?: AbortSignal } = {}
): Promise<DefinitionInputTemplate | null> {
  try {
    return await api<DefinitionInputTemplate>(
      `definitions/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}/input-template`,
      {},
      options
    );
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null;
    throw error;
  }
}

// The routes that serve a stored payload whole as the body: a job's input, its result, and one checkpoint's value.
export const payloadRoutes = {
  input: (jobRef: string) => `jobs/${encodeURIComponent(jobRef)}/input`,
  result: (jobRef: string) => `jobs/${encodeURIComponent(jobRef)}/result`,
  checkpointValue: (jobRef: string, kind: string, name: string) =>
    `jobs/${encodeURIComponent(jobRef)}/checkpoints/${encodeURIComponent(kind)}/${encodeURIComponent(name)}/value`
};

const JSON_FORMAT_ID = 1;

function parsePayloadFormatHeader(response: Response): number | null {
  const raw = response.headers.get('X-Acta-Payload-Format')?.trim() ?? '';
  if (!/^\d{1,3}$/.test(raw)) return null;
  const parsed = Number(raw);
  return parsed >= 0 && parsed <= 255 ? parsed : null;
}

function decodeStrictJsonUtf8(bytes: Uint8Array): string | null {
  try {
    const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
    JSON.parse(text);
    return text;
  } catch {
    return null;
  }
}

// GET /jobs/{jobRef}/input answers the stored payload bytes as application/octet-stream with X-Acta-Payload-Format.
// When the format is JSON (1) and the bytes are valid UTF-8 JSON, return the raw text so every digit is kept;
// otherwise return null (no input, job gone, non-JSON format, or malformed stored JSON).
export async function getJobInputJson(jobRef: string, options: { signal?: AbortSignal } = {}): Promise<string | null> {
  const response = await send(apiUrl(payloadRoutes.input(jobRef)), { signal: options.signal });
  if (response.status === 204 || response.status === 404) return null;
  if (!response.ok) throw await problemError(response);
  const isOctet = response.headers.get('Content-Type')?.startsWith('application/octet-stream') === true;
  if (!isOctet || parsePayloadFormatHeader(response) !== JSON_FORMAT_ID) return null;
  return decodeStrictJsonUtf8(new Uint8Array(await response.arrayBuffer()));
}

// Saves what a payload route answers as a file. A link the browser follows itself can name no ledger, so the body is
// fetched as every other call is and handed to the browser from memory; a stored payload is small enough to hold.
export async function downloadPayload(path: string, fileName: string): Promise<void> {
  const response = await send(apiUrl(path), {});
  if (!response.ok) throw await problemError(response);
  if (response.status === 204) throw new Error('Nothing is stored there.');
  const url = URL.createObjectURL(await response.blob());
  const link = Object.assign(document.createElement('a'), { href: url, download: fileName });
  document.body.append(link);
  link.click();
  link.remove();
  // A browser may read the address only after the click returns.
  setTimeout(() => URL.revokeObjectURL(url));
}

// What one payload route answered: valid JSON bytes (format 1) as exact text, any other body (or malformed JSON
// under format 1) as base64 under its format id, nothing stored, or a body past the limit, which is never held.
export type PayloadRead =
  | { kind: 'json'; text: string }
  | { kind: 'bytes'; formatId: number; base64: string }
  | { kind: 'none' }
  | { kind: 'over'; byteLength: number };

// Reads one payload route (payloadRoutes). Every payload route answers application/octet-stream with
// X-Acta-Payload-Format; any other answer, such as a sign-in page a proxy put in its place, throws, as does a 404
// for a job that is gone.
export async function getJobPayload(path: string, options: { signal?: AbortSignal; limit: number }): Promise<PayloadRead> {
  const response = await send(apiUrl(path), { signal: options.signal });
  if (response.status === 204) return { kind: 'none' };
  if (!response.ok) throw await problemError(response);
  const formatId = parsePayloadFormatHeader(response);
  if (!(response.headers.get('Content-Type')?.startsWith('application/octet-stream') && formatId !== null)) {
    await response.body?.cancel();
    throw new ApiError(response.status, 'Not a payload.', 'The server answered with something other than the stored payload.', null);
  }
  const declared = Number(response.headers.get('Content-Length') ?? NaN);
  if (Number.isFinite(declared) && declared > options.limit) {
    await response.body?.cancel();
    return { kind: 'over', byteLength: declared };
  }
  const body = await readUpTo(response, options.limit);
  if (typeof body === 'number') return { kind: 'over', byteLength: body };
  if (formatId === JSON_FORMAT_ID) {
    const text = decodeStrictJsonUtf8(body);
    if (text !== null) return { kind: 'json', text };
  }
  let binary = '';
  for (const byte of body) binary += String.fromCharCode(byte);
  return { kind: 'bytes', formatId, base64: btoa(binary) };
}

// The body's bytes, or only its length once it passes the limit: past it the rest is counted and dropped, never held.
async function readUpTo(response: Response, limit: number): Promise<Uint8Array | number> {
  const reader = response.body?.getReader();
  if (!reader) return new Uint8Array(0);
  const chunks: Uint8Array[] = [];
  let total = 0;
  for (let next = await reader.read(); !next.done; next = await reader.read()) {
    total += next.value.length;
    if (total <= limit) chunks.push(next.value);
  }
  if (total > limit) return total;
  const body = new Uint8Array(total);
  let at = 0;
  for (const chunk of chunks) {
    body.set(chunk, at);
    at += chunk.length;
  }
  return body;
}

// A failed read as the API's problem; a 401 is read as every other call's is.
async function problemError(response: Response): Promise<ApiError> {
  if (response.status === 401) return unauthorized(response);
  const problem = (await parseJson(response)).body;
  return new ApiError(
    response.status,
    problemValue(problem, 'title'),
    problemValue(problem, 'detail'),
    problemValue(problem, 'traceId'),
    problemValue(problem, 'reasonCode')
  );
}

// POST /jobs enqueue outcome: the assigned public ref and the coarse action ('inserted' for a fresh
// row, 'deduplicated' when an idempotencyKey matched an existing job).
export interface JobEnqueueResult {
  jobRef: string;
  action: 'inserted' | 'deduplicated';
}

export interface EnqueueJobRequest {
  jobNamespace: string;
  jobName: string;
  input?: RawJson;
  idempotencyKey?: string | null;
  correlationKey?: string | null;
  tenantName?: string | null;
  priority?: string | null;
  delaySeconds?: number | null;
  lane?: string | null;
  concurrencyKey?: string | null;
  // Left out of the request when empty, so a job enqueued without tags carries none, as before.
  tags?: EnqueueTag[];
}

export interface EnqueueTag {
  name: string;
  value: string | null;
}

// Enqueue a job through POST /jobs. A 201 returns the ref + action; validation (400), an enqueue
// rejection (409), and an over-size input (413) all throw an ApiError carrying the problem detail so
// the form can surface it inline. `input` is the payload envelope around the operator's JSON text, sent
// verbatim (jsonPayload in lib/rawJson.ts); an absent input stays absent.
export async function enqueueJob(spec: EnqueueJobRequest): Promise<JobEnqueueResult> {
  const { response, body } = await request<JobEnqueueResult>({
    path: 'jobs',
    method: 'POST',
    headers: controlHeaders(),
    body: {
      jobNamespace: spec.jobNamespace.trim(),
      jobName: spec.jobName.trim(),
      input: spec.input ?? undefined,
      idempotencyKey: spec.idempotencyKey?.trim() || null,
      correlationKey: spec.correlationKey?.trim() || null,
      tenantName: spec.tenantName?.trim() || null,
      priority: spec.priority || null,
      delaySeconds: spec.delaySeconds ?? null,
      lane: spec.lane?.trim() || null,
      concurrencyKey: spec.concurrencyKey?.trim() || null,
      tags: spec.tags && spec.tags.length > 0 ? spec.tags : undefined
    }
  });

  if (response.ok && body && typeof body === 'object' && 'jobRef' in (body as object)) {
    return body;
  }

  throw new ApiError(response.status, 'Invalid response.', null, null);
}

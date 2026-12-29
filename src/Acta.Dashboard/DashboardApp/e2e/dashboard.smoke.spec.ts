import { readFileSync } from 'node:fs';
import AxeBuilder from '@axe-core/playwright';
import { expect, test, type Page, type Route, type Locator } from '@playwright/test';
import { routeMetadata, type RouteName } from '../src/routes';
import { BUILTIN_THEMES } from '../src/theme/themes';

// The API refuses a query parameter a route does not declare, so the mock does too: each route's declared names,
// from the OpenAPI document, keyed by method and by the path as a pattern.
type OpenApiParameter = { name: string; in: string };
type OpenApiParameterOrRef = OpenApiParameter | { $ref: string };
type OpenApiOperation = { parameters?: OpenApiParameterOrRef[] };
const openApi = JSON.parse(readFileSync(new URL('../../../../docs/reference/openapi.json', import.meta.url), 'utf8')) as {
  paths: Record<string, Record<string, OpenApiOperation>>;
  components?: { parameters?: Record<string, OpenApiParameter> };
};
const resolveParameter = (entry: OpenApiParameterOrRef): OpenApiParameter | undefined => {
  if ('$ref' in entry) {
    const prefix = '#/components/parameters/';
    return entry.$ref.startsWith(prefix) ? openApi.components?.parameters?.[entry.$ref.slice(prefix.length)] : undefined;
  }
  return entry;
};
const declaredQueries = Object.entries(openApi.paths).flatMap(([template, operations]) =>
  Object.entries(operations).map(([method, operation]) => ({
    method: method.toUpperCase(),
    path: new RegExp('^' + template.replace(/^\/v1\//, '').replace(/\{[^}]+\}/g, '[^/]+') + '$'),
    names: new Set(
      (operation.parameters ?? [])
        .map(resolveParameter)
        .filter((p): p is OpenApiParameter => p?.in === 'query')
        .map((p) => p.name.toLowerCase())
    )
  }))
);
const undeclaredQuery = (method: string, path: string, url: URL): string | undefined => {
  const route = declaredQueries.find((r) => r.method === method && r.path.test(path));
  return route && [...url.searchParams.keys()].find((name) => !route.names.has(name.toLowerCase()));
};

// The built-in themes, as the Appearance popover lists them: the dark ones, then the light.
const THEMES = BUILTIN_THEMES.map((theme) => theme.id);
/** What the page's stylesheet makes of each token, as #rrggbb. A derived colour is a mix the browser resolves, so each is read from a painted pixel. */
const painted = (page: Page, tokens: string[]) =>
  page.evaluate((tokens) => {
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = 1;
    const context = canvas.getContext('2d', { willReadFrequently: true })!;
    const probe = document.body.appendChild(document.createElement('i'));
    const colours = tokens.map((token) => {
      probe.style.color = `var(${token})`;
      context.fillStyle = getComputedStyle(probe).color;
      context.fillRect(0, 0, 1, 1);
      return '#' + [...context.getImageData(0, 0, 1, 1).data].slice(0, 3).map((channel) => channel.toString(16).padStart(2, '0')).join('');
    });
    probe.remove();
    return colours;
  }, tokens);

const jobRef = 'job_019f9b3509487d1b911f2020158384a3';
const timestamp = '2026-07-14T08:00:00Z';
// The detail a job route's 404 gives for a ref Acta minted, which holds its mint time; and such a ref that names no job.
const notFoundHint = (minted: string) =>
  `The ref was minted at ${minted}. If a job held it, the job's retention may have removed it; ` +
  'a ref minted moments ago may belong to a transaction that has not committed.';
const goneJobRef = 'job_019f5fa2a1687c3e9b5d2a4f6e8c1d07';
const goneJobHint = notFoundHint('2026-07-14T07:58:41.512Z');
// On a named ledger every ref the server hands out is an address: the ref, then @ and the ledger's name.
const ledger = 'eu';
const jobAddress = `${jobRef}@${ledger}`;

const paged = <T>(items: T[]) => ({ items, nextCursor: null, hasMore: false, pageSize: 50, totalCount: items.length });

// The rows an outbox source holds quarantined where a test needs some and does not care which.
const quarantinedRows = ['job_019f9b3509487d1b911f2020158384c1', 'job_019f9b3509487d1b911f2020158384c2', 'job_019f9b3509487d1b911f2020158384c3'];

const job = {
  jobRef,
  lineageRootJobRef: null,
  parentJobRef: null,
  idempotencyKey: 'invoice-42',
  correlationKey: 'order-42',
  jobNamespace: 'billing',
  jobName: 'send-invoice',
  tenantName: null,
  status: 'failed',
  priority: 'normal',
  executionNumber: 1,
  failureCount: 1,
  inputFormatId: 1,
  inputByteLength: 16,
  resultFormatId: 0,
  resultByteLength: null,
  nextRunAtUtc: null,
  leasedByWorkerRef: null,
  leaseExpiresAtUtc: null,
  concurrencyKey: null,
  retentionUntilUtc: '2026-08-14T08:00:00Z',
  createdAtUtc: '2026-07-14T07:55:00Z',
  modifiedAtUtc: timestamp
};

// The failed attempt's one event: the job's final failure, which closes attempt 1.
const event = {
  eventId: '90',
  eventCode: 'job.failed',
  createdAtUtc: timestamp,
  jobNamespace: 'billing',
  entity: 'job',
  entityId: '4242',
  subject: jobRef,
  jobName: 'send-invoice',
  jobRef,
  lineageRootJobRef: null,
  tenantName: null,
  workerRef: 'wrk_019f9b3508007e4dbfd13d9d20bc81f4',
  executionNumber: 1,
  durationMs: 125,
  message: 'Invoice provider timed out.',
  actor: null,
  detailsText: '{"reason":"unhandled-exception"}'
};

// A shared availability calendar: version 2 is current, version 3 a draft that opens Saturday mornings.
const calendarVersions = [
  { version: 3, status: 'draft', contentHash: 'c3', createdAtUtc: timestamp, publishedAtUtc: null, modifiedAtUtc: timestamp },
  { version: 2, status: 'published', contentHash: 'c2', createdAtUtc: '2026-07-01T08:00:00Z', publishedAtUtc: '2026-07-02T08:00:00Z', modifiedAtUtc: '2026-07-02T08:00:00Z' },
  { version: 1, status: 'superseded', contentHash: 'c1', createdAtUtc: '2026-06-01T08:00:00Z', publishedAtUtc: '2026-06-02T08:00:00Z', modifiedAtUtc: '2026-07-02T08:00:00Z' }
];
const weekdays = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday'];
const officeHours = (shown: number) => ({
  calendar: {
    jobNamespace: 'sys',
    calendarName: 'office-hours',
    role: 'availability',
    currentVersion: 2,
    latestVersion: 3,
    shownVersion: shown,
    shownStatus: calendarVersions.find((v) => v.version === shown)?.status ?? 'draft',
    definition: {
      kind: 'weekly-availability',
      timeZone: 'schedule',
      weekly: shown === 3
        ? [{ days: weekdays, windows: [['09:00', '17:00']] }, { days: ['Saturday'], windows: [['09:00', '12:00']] }]
        : [{ days: weekdays, windows: [['09:00', '17:00']] }]
    }
  },
  versions: { items: calendarVersions, nextCursor: null, hasMore: false, totalCount: calendarVersions.length },
  dependents: {
    items: [
      { jobNamespace: 'billing', jobName: 'send-invoice', scheduleName: 'nightly', binding: 'availability', status: 'active', scheduledDelivery: 'permanent' }
    ],
    nextCursor: null,
    hasMore: false,
    totalCount: 1
  }
});
const officeHoursPreview = (version: number) => ({
  role: 'availability',
  version,
  currentVersion: 2,
  occurrencesUtc: [],
  currentOccurrencesUtc: [],
  windows: [
    { startUtc: '2026-07-17T07:00:00Z', endUtc: '2026-07-17T15:00:00Z' },
    ...(version === 3 ? [{ startUtc: '2026-07-18T07:00:00Z', endUtc: '2026-07-18T10:00:00Z' }] : []),
    { startUtc: '2026-07-20T07:00:00Z', endUtc: '2026-07-20T15:00:00Z' }
  ],
  currentWindows: [
    { startUtc: '2026-07-17T07:00:00Z', endUtc: '2026-07-17T15:00:00Z' },
    { startUtc: '2026-07-20T07:00:00Z', endUtc: '2026-07-20T15:00:00Z' }
  ],
  schedules: [{ jobNamespace: 'billing', jobName: 'send-invoice', scheduleName: 'nightly', binding: 'availability', status: 'active', overdue: false }],
  schedulesTotal: 1,
  overdueTotal: 0
});

// An open alert about the failed job, as the Alerts list reads it.
const alertRow = {
  alertRef: 'alr_019f9b3508007e4dbfd13d9d20bc81f4', jobNamespace: 'billing', jobRef, severity: 'error', kind: 'final-failure',
  title: "Job 'send-invoice' failed", message: 'Terminal failure: Invoice provider timed out.', channelName: 'default', occurrenceCount: 3,
  resolvedAtUtc: null, deliveryStatus: 'delivered', retryCount: 0, retryAfterUtc: null, createdAtUtc: timestamp, modifiedAtUtc: timestamp, acknowledgedAtUtc: null
};

// A nightly schedule whose next evaluation was due the given time ago.
const scheduleRow = (evaluatedAgoMs: number) => ({
  jobNamespace: 'billing', jobName: 'send-invoice', jobRef: null, scheduleName: 'nightly', expressionKind: 'cron',
  expression: '0 2 * * *', timeZoneId: 'UTC', misfireStrategy: 'catch-up-once', nextOccurrenceAtUtc: new Date(Date.now() - evaluatedAgoMs).toISOString(),
  nextEvaluationAtUtc: new Date(Date.now() - evaluatedAgoMs).toISOString(), evaluationStatus: 'scheduled', status: 'active', pausedUntilUtc: null,
  createdAtUtc: '2026-07-01T00:00:00Z', modifiedAtUtc: '2026-07-01T00:00:00Z', version: 1, maxOutstanding: 1, outstandingCount: 0, fullBehavior: 'skip',
  scheduledDelivery: 'per-occurrence', expireAfterSeconds: null, expireAction: null, availabilityCalendarName: null, startAtUtc: null, endBeforeUtc: null
});

// A worker seen just now, on the given build.
const workerRow = (workerRef: string, deploymentVersion: string, status: string) => {
  const seen = new Date().toISOString();
  return {
    workerRef, status, jobNamespace: 'billing', hostName: 'host-1', deploymentVersion, engineVersion: '1.0.0', dotnetVersion: '.NET 10.0',
    processId: 4242, maxConcurrentExecutors: 8, lastSeenAtUtc: seen, stale: false, startedAtUtc: seen, modifiedAtUtc: seen
  };
};

// Two registered tenants, one of them suspended.
const tenantRows = [
  {
    tenantName: 'acme-industries', displayName: 'Acme Industries', description: 'Enterprise plan, invoiced monthly.', status: 'active',
    createdAtUtc: '2026-06-01T08:00:00Z', modifiedAtUtc: timestamp, version: 2
  },
  { tenantName: 'globex', displayName: 'Globex', description: null, status: 'suspended', createdAtUtc: '2026-06-03T08:00:00Z', modifiedAtUtc: timestamp, version: 3 }
];

// The send-invoice definition as its page reads it: the code's policy, an operator override of the attempt budget, and
// the policy in force.
const sendInvoiceDefinition = {
  jobNamespace: 'billing',
  jobName: 'send-invoice',
  status: 'active',
  definitionHash: '6f1c2a9e4b7d03f58e2a1c9b7d4f6e0a3b5c8d1e2f4a6b8c0d2e4f6a8b0c2d4e',
  createdDeploymentVersion: '1.6.1+b81d04e',
  inputTypeName: 'Billing.SendInvoice',
  inputFormatId: 1,
  inputFormatName: 'json',
  resultTypeName: 'Billing.InvoiceReceipt',
  resultFormatId: 1,
  resultFormatName: 'json',
  priority: 'normal',
  priorityEffective: 'normal',
  maxAttempts: 3,
  maxAttemptsEffective: 5,
  concurrencyLimit: 4,
  concurrencyLimitEffective: 4,
  rateLimit: '100/m',
  rateLimitEffective: '100/m',
  rateName: 'stripe',
  lane: null,
  backoff: '1m..1d x2 ~10%',
  backoffEffective: '1m..1d x2 ~10%',
  executionTimeoutSeconds: 300,
  executionTimeoutSecondsEffective: 300,
  deadlineSeconds: 0,
  deadlineSecondsEffective: 0,
  deadlineBehavior: 'strict',
  deadlineBehaviorEffective: 'strict',
  retentionSeconds: 7_776_000,
  retentionSecondsEffective: 7_776_000,
  eventRecording: 'audit',
  eventRecordingEffective: 'audit',
  alertProfile: 'on-failure',
  alertProfileEffective: 'on-failure',
  firingFailurePolicy: 'continue',
  scheduledDelivery: 'per-occurrence',
  alertChannelName: null,
  alertChannelNameEffective: null,
  runbookUrl: null,
  runbookUrlEffective: null,
  displayName: null,
  displayNameEffective: null,
  description: 'Sends the invoice for a closed order.',
  descriptionEffective: 'Sends the invoice for a closed order.',
  overrides: {
    priority: null, maxAttempts: 5, concurrencyLimit: null, rateLimit: null, backoff: null, executionTimeoutSeconds: null, deadlineSeconds: null,
    deadlineBehavior: null, retentionSeconds: null, eventRecording: null, alertProfile: null, alertChannelName: null, runbookUrl: null,
    displayName: null, description: null
  },
  createdAtUtc: '2026-07-01T00:00:00Z',
  modifiedAtUtc: timestamp,
  version: 2
};

// The send-invoice definition's performance over the range the page asks for: thirty successes in every interval, whose
// tail grows late in the range, and a failure in every fifth interval.
const performanceRead = (url: URL) => {
  const fromMs = Date.parse(url.searchParams.get('fromUtc')!);
  const toMs = Date.parse(url.searchParams.get('toUtc')!);
  const intervalSeconds = Number(url.searchParams.get('intervalSeconds'));
  const count = (toMs - fromMs) / (intervalSeconds * 1000);
  const executions = (executionCount: number, p50Ms: number | null, p95Ms = p50Ms, p99Ms = p95Ms) => ({ executionCount, p50Ms, p95Ms, p99Ms });
  const bins = (edges: number[], counts: number[]) => counts.map((executionCount, i) => ({ fromMs: edges[i], toMs: edges[i + 1], executionCount }));
  return {
    fromUtc: new Date(fromMs).toISOString(),
    toUtc: new Date(toMs).toISOString(),
    intervalSeconds,
    executionsHasMore: false,
    oldestAtUtc: new Date(fromMs).toISOString(),
    succeeded: executions(30 * count, 240, 450, 1800),
    failed: executions(Math.ceil(count / 5), 35, 900, 900),
    succeededBins: bins([160, 200, 250, 320, 400, 500, 630, 800, 1000, 1300, 1600, 2000, 2500, 3200], [180, 610, 420, 150, 30, 6, 2, 0, 12, 14, 9, 6, 1]),
    failedBins: bins([32, 40, 50, 63, 80, 100, 130, 160, 200, 250, 320, 400, 500, 630, 800, 1000], [5, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2]),
    intervals: Array.from({ length: count }, (_, index) => ({
      startAtUtc: new Date(fromMs + index * intervalSeconds * 1000).toISOString(),
      succeeded: index > count * 0.6 ? executions(30, 230, 1600, 3200) : executions(30, 220 + (index % 3) * 10, 1000, 2000),
      failed: index % 5 === 0 ? executions(1, 35) : executions(0, null)
    }))
  };
};

async function mockDashboard(
  page: Page,
  options: {
    controls: boolean;
    catalogPages?: boolean;
    onRestart?: () => void;
    onPublish?: (body: unknown) => void;
    onEnqueue?: (body: unknown) => void;
    // Set, the Overview lists one outbox source that holds these quarantined rows: its list reads them, and a requeue
    // or a discard takes rows out of them as the relay would, the named ones or every one quarantined at that moment.
    quarantined?: string[];
    // The rows the Workers list and a worker's page read; none unless a test names them.
    workers?: unknown[];
    // The rows the Alerts list and an alert's page read; none unless a test names them.
    alerts?: unknown[];
    // The rows the Tenants list and a tenant's page read; none unless a test names them.
    tenants?: unknown[];
    // The rows the Schedules list and a schedule's page read; none unless a test names them.
    schedules?: unknown[];
    // The rows the Jobs list reads; the one failed job unless a test names them.
    jobs?: unknown[];
    // The rows the Definitions list reads; send-invoice alone unless a test names them.
    definitions?: unknown[];
    // The namespaces the host has; billing alone unless a test names them.
    namespaces?: string[];
    // The permissions capabilities say the caller holds; all four unless a test names them.
    permissions?: string[];
    // Set, a restart answers 403 as a revoked grant would.
    refuseControls?: boolean;
    // While it answers true, every call answers 401 with no body, as an API route does for a lapsed sign-in.
    sessionEnded?: () => boolean;
    // While it answers true, no call is answered, as when the dashboard process is down.
    offline?: () => boolean;
    // While it answers true, a call is taken and never answered, as when the process accepts requests and stalls.
    stalled?: () => boolean;
    // Sees the path of every call, so a test can count what the page sent.
    onRequest?: (path: string) => void;
    // The checkpoints the job's detail read carries; none unless a test names them.
    checkpoints?: unknown[];
    // Called for each DELETE of the job's approval signal, which then answers applied.
    onClearSignal?: () => void;
    // The job row the detail read carries; the failed job unless a test names one.
    jobRow?: Record<string, unknown>;
    // The events the job's timeline reads; the one failure unless a test names them.
    jobEvents?: unknown[];
    // The events the events feed reads; the one failure unless a test names them.
    feedEvents?: unknown[];
    // The rows the job's steps read answers, newest first; none unless a test names them, and 'fault' answers a 503.
    steps?: unknown[] | 'fault';
    // Called for each read of the job's result, which answers {"sent":true}.
    onResultRead?: () => void;
    // Called for each read of the job's input, which answers {"invoiceId":42}.
    onInputRead?: () => void;
    // Sees each input update's body; the update applies when its expectedVersion is the job's version, and moves it.
    onInputUpdate?: (body: Record<string, unknown>) => void;
    // Writes made elsewhere: each one moves the job's version, as another operator's update would.
    otherWrites?: { count: number };
    // The ledgers the host lists; eu alone, its own, unless a test names them. Each other one is reached through it.
    ledgers?: { ledgerName: string; isHome: boolean }[];
    // What a listed ledger answers in place of its data, by name.
    ledgerFaults?: Record<string, 'unreachable' | 'unauthorized' | 'mismatch'>;
    // The display name a ledger answers with, by its name; one not listed has none.
    ledgerDisplayNames?: Record<string, string>;
    // The description a ledger answers with, by its name; one not listed has none.
    ledgerDescriptions?: Record<string, string>;
    // Counts a listed ledger's overview answers over the mock's own, by name.
    overviews?: Record<string, Record<string, number>>;
    // Sees the ledger each call names, or null, with its path.
    onLedger?: (asked: string | null, path: string) => void;
  }
): Promise<void> {
  let inputUpdates = 0;
  const jobVersion = () =>
    Number((options.jobRow ?? job).version ?? 0) + inputUpdates + (options.otherWrites?.count ?? 0);
  await page.route('**/api/v1/**', async (route: Route) => {
    const request = route.request();
    const url = new URL(request.url());
    const sent = url.pathname.split('/api/v1/')[1] ?? '';
    // The ledger the call names. The mock's own is eu; an answer for any other is relayed, says so in the same header,
    // and hands out that ledger's addresses.
    const asked = request.headers()['x-acta-ledger'] ?? null;
    const relayed: Record<string, string> = asked !== null && asked !== ledger ? { 'X-Acta-Ledger': asked } : {};
    // A ledger takes a ref addressed to it as the bare ref, as the server does its own.
    const path = sent.replace(new RegExp(`(?:@|%40)${asked ?? ledger}(?=/|$)`, 'g'), '');
    const json = (body: unknown, status = 200) =>
      route.fulfill({
        status,
        contentType: 'application/json',
        headers: relayed,
        body: JSON.stringify(body).replaceAll(`@${ledger}"`, `@${asked ?? ledger}"`)
      });
    options.onRequest?.(sent);
    options.onLedger?.(asked, sent);
    const undeclared = undeclaredQuery(request.method(), path, url);
    if (undeclared) {
      return json({ title: 'Invalid request.', status: 400, detail: `Unknown query parameter '${undeclared}'.` }, 400);
    }
    if (options.offline?.()) {
      return route.abort('connectionrefused');
    }
    if (options.stalled?.()) {
      return;
    }
    if (options.sessionEnded?.()) {
      return route.fulfill({ status: 401, body: '' });
    }
    // A ref addressed to any other ledger is refused before it is used, on every route, as the server refuses it.
    const foreign = /((?:job|wrk|alr)_[0-9a-f]{32})(?:@|%40)([a-z](?:[a-z0-9-]{0,14}[a-z0-9])?)/.exec(path);
    if (foreign) {
      const detail = `${foreign[1]} is addressed to ledger '${foreign[2]}', and this database is ledger '${ledger}'.`;
      return json({ title: 'Invalid request.', status: 400, detail, reasonCode: 'ledger-mismatch' }, 400);
    }

    // The list is the host's own answer. Every other route but the host's capabilities needs a ledger's name, as on a
    // host whose ledger has one, and a listed ledger that is in trouble answers its trouble for every route.
    const listed = options.ledgers ?? [{ ledgerName: ledger, isHome: true }];
    if (path === 'ledgers') return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(paged(listed)) });
    if (asked === null && path !== 'capabilities') {
      const detail = `This host's ledger is '${ledger}'. Send X-Acta-Ledger with the name of the ledger the request is for.`;
      return json({ title: 'Invalid request.', status: 400, detail, reasonCode: 'ledger-required' }, 400);
    }
    if (asked !== null && !listed.some((item) => item.ledgerName === asked)) {
      return json({ title: 'Invalid request.', status: 400, detail: `This host reaches no ledger asked '${asked}'.`, reasonCode: 'ledger-mismatch' }, 400);
    }
    const fault = asked === null ? undefined : options.ledgerFaults?.[asked];
    if (fault === 'unreachable') {
      const body = { title: 'Ledger unreachable.', status: 502, detail: `Ledger '${asked}' did not answer.`, reasonCode: 'ledger-unreachable' };
      return route.fulfill({ status: 502, contentType: 'application/json', body: JSON.stringify(body) });
    }
    if (fault === 'unauthorized') return route.fulfill({ status: 401, headers: relayed, body: '' });
    if (fault === 'mismatch') {
      return json({ title: 'Invalid request.', status: 400, detail: `This database is ledger 'other'.`, reasonCode: 'ledger-mismatch' }, 400);
    }

    if (path === 'capabilities') {
      return json({
        controlsEnabled: options.controls,
        engineVersion: 'test',
        provider: 'mock',
        confirmationHeader: 'X-Acta-Control',
        permissions: options.permissions ?? ['acta.read', 'acta.enqueue', 'acta.control', 'acta.admin'],
        ledger: { ledgerName: asked ?? ledger, displayName: options.ledgerDisplayNames?.[asked ?? ledger ?? ''] ?? null, description: options.ledgerDescriptions?.[asked ?? ledger ?? ''] ?? null }
      });
    }
    const namespaceRow = (jobNamespace: string) => ({ jobNamespace, status: 'active', ownerTeam: null, description: null, deploymentVersion: '1.6.2+5c0ffee', version: 1 });
    const namespaces = options.namespaces ?? ['billing'];
    if (path === 'namespaces') return json(paged(namespaces.map(namespaceRow)));
    const namespace = namespaces.find((name) => path === `namespaces/${name}`);
    if (namespace) return json(namespaceRow(namespace));
    if (path === 'overview') {
      return json({
        readyCount: 0,
        executingCount: 0,
        failedCount: 1,
        oldestReadyAgeSeconds: 0,
        unresolvedAlertCount: 0,
        unresolvedCriticalAlertCount: 0,
        deadWorkerCount: 0,
        staleWorkerCount: 0,
        dueSoonScheduleCount: 0,
        executorCapacity: 8,
        scheduleLagSeconds: null,
        ...(asked === null ? {} : options.overviews?.[asked])
      });
    }
    if (path === 'jobs' && request.method() === 'GET') return json(paged(options.jobs ?? [job]));
    if (path === 'jobs' && request.method() === 'POST') {
      options.onEnqueue?.(request.postDataJSON());
      return json({ jobRef, action: 'inserted' }, 201);
    }
    // The Overview's outbox sources read had no fixture, so every test that lands on the Overview
    // failed at its first assertion rather than on anything it was written to check.
    if (path === 'outbox/sources') {
      const source = {
        jobNamespace: 'billing',
        jobRef,
        lastTickAtUtc: new Date(Date.now() - 42_000).toISOString(),
        backlog: 0,
        quarantineTotal: options.quarantined?.length ?? 0,
        isLocal: true
      };
      return json(paged(options.quarantined ? [source] : []));
    }
    if (path === 'outbox/billing/quarantined') return json(paged((options.quarantined ?? []).map((ref) => ({ jobRef: ref }))));
    if (options.quarantined && /^outbox\/billing\/(requeue|discard)$/.test(path) && request.method() === 'POST') {
      const taken = (request.postDataJSON() as { jobRefs?: string[] }).jobRefs ?? [...options.quarantined];
      options.quarantined.splice(0, options.quarantined.length, ...options.quarantined.filter((ref) => !taken.includes(ref)));
      return json({ action: 'accepted', pendingSinceUtc: null }, 202);
    }
    if (path === 'alerts') return json(paged(options.alerts ?? []));
    if (path === 'workers') return json(paged(options.workers ?? []));
    if (path === 'schedules') return json(paged(options.schedules ?? []));
    const scheduleMatch = options.schedules?.find((row) => {
      const s = row as Record<string, unknown>;
      return path === `schedules/${s.jobNamespace}/${s.jobName}/${s.scheduleName}`;
    });
    if (scheduleMatch && request.method() === 'GET') {
      return json({ origin: 'declared', tenantName: null, inputFormat: null, inputText: null, ...(scheduleMatch as object) });
    }
    if (path === 'tenants') return json(paged(options.tenants ?? []));
    // A worker's, an alert's, or a tenant's page reads the listed row its path names; any other is not found.
    const named = (rows: unknown[] | undefined, collection: string, key: string) =>
      rows?.find((row) => path === `${collection}/${(row as Record<string, unknown>)[key]}`);
    const row = named(options.workers, 'workers', 'workerRef') ?? named(options.alerts, 'alerts', 'alertRef') ?? named(options.tenants, 'tenants', 'tenantName');
    if (row) return json(row);
    if (/^(definitions|namespaces|tenants)\/.+\/tags$/.test(path)) return json(paged([{ name: 'team', value: 'payments' }]));
    if (path === 'definitions') {
      const definition = (jobName: string) => ({
        jobNamespace: 'billing',
        jobName,
        status: 'active',
        inputTypeName: 'SendInvoice',
        resultTypeName: null,
        priorityEffective: 'normal',
        priorityOverride: null,
        maxAttemptsEffective: 3,
        maxAttemptsOverride: null,
        modifiedAtUtc: timestamp
      });
      // The enqueue picker walks the catalog in pages of 100; the job on page three proves the walk.
      if (options.catalogPages) {
        const all = ['send-invoice', ...Array.from({ length: 204 }, (_, i) => `report-${String(i + 1).padStart(3, '0')}`)];
        const cursor = url.searchParams.get('cursor');
        const start = cursor === 'page-2' ? 100 : cursor === 'page-3' ? 200 : 0;
        const items = all.slice(start, start + 100).map(definition);
        const next = start + 100 < all.length ? (start === 0 ? 'page-2' : 'page-3') : null;
        return json({ items, nextCursor: next, hasMore: next !== null, pageSize: 100, totalCount: all.length });
      }
      return json(paged(options.definitions ?? [definition('send-invoice')]));
    }
    if (path === 'definitions/billing/send-invoice') return json(sendInvoiceDefinition);
    if (path === 'definitions/billing/send-invoice/performance') return json(performanceRead(url));
    if (path === 'calendars') {
      const families = [
        {
          jobNamespace: 'sys',
          calendarName: 'office-hours',
          role: 'availability',
          currentVersion: 2,
          latestVersion: 3,
          latestStatus: 'draft',
          publishedAtUtc: '2026-07-02T08:00:00Z',
          modifiedAtUtc: timestamp,
          dependentCount: 1
        },
        {
          jobNamespace: 'billing',
          calendarName: 'support-window',
          role: 'availability',
          currentVersion: 1,
          latestVersion: 1,
          latestStatus: 'published',
          publishedAtUtc: '2026-07-02T08:00:00Z',
          modifiedAtUtc: timestamp,
          dependentCount: 0
        }
      ];
      const status = url.searchParams.get('latestStatus');
      return json(paged(families.filter((family) => !status || family.latestStatus === status)));
    }
    if (path === 'calendars/sys/office-hours/detail') return json(officeHours(Number(url.searchParams.get('version') ?? '2')));
    if (path === 'calendars/sys/office-hours/preview') return json(officeHoursPreview(Number(url.searchParams.get('version') ?? '2')));
    if (path === 'calendars/sys/office-hours/publish' && request.method() === 'POST') {
      if (!options.controls) return json({ title: 'Controls disabled.' }, 404);
      options.onPublish?.(request.postDataJSON());
      return json({ action: 'applied', version: 3, retimedSchedules: ['billing/send-invoice/nightly'], overdueSchedules: [], reason: null });
    }
    if (path === 'jobs/by-idempotency-key') return json(job);
    // The namespace's deployments over the range the performance panel asks for, newest first: the same version deployed
    // again, and before it a deploy that changed the version.
    if (path === 'events' && url.searchParams.get('eventCode') === 'namespace.deployed' && url.searchParams.has('createdFromUtc')) {
      const fromMs = Date.parse(url.searchParams.get('createdFromUtc')!);
      const spanMs = Date.parse(url.searchParams.get('createdToUtc')!) - fromMs;
      const deployed = (share: number, deploymentVersion: string, previousDeploymentVersion: string) => ({
        ...event,
        eventId: String(100 + share * 100),
        eventCode: 'namespace.deployed',
        createdAtUtc: new Date(fromMs + share * spanMs).toISOString(),
        entity: 'namespace',
        entityId: '1',
        subject: 'billing',
        jobName: null,
        jobRef: null,
        workerRef: null,
        executionNumber: null,
        durationMs: null,
        message: null,
        detailsText: JSON.stringify({ deploymentVersion, previousDeploymentVersion })
      });
      return json(paged([deployed(0.8, '1.6.2+5c0ffee', '1.6.2+5c0ffee'), deployed(0.55, '1.6.2+5c0ffee', '1.6.1+b81d04e')]));
    }
    if (path === `jobs/${jobRef}/events`) return json(paged(options.jobEvents ?? [event]));
    if (path === 'events') return json(paged(options.feedEvents ?? [event]));
    if (path === `jobs/${jobRef}/steps`) {
      if (options.steps === 'fault') return json({ title: 'Service unavailable.', status: 503 }, 503);
      return json(paged(options.steps ?? []));
    }
    // The aggregate the detail page actually reads (JobDetailView in api.ts). Without it the
    // page rendered its title and nothing else, so three tests failed at their first assertion
    // rather than on what they were written to check.
    if (path === `jobs/${jobRef}/detail`) {
      return json({
        job: { ...(options.jobRow ?? job), version: jobVersion() },
        checkpoints: {
          items: options.checkpoints ?? [],
          nextCursor: null,
          hasMore: false,
          totalCount: options.checkpoints?.length ?? 0
        },
        explain: {
          headline: 'The latest attempt failed in the invoice provider.',
          activeWait: null,
          lease: null,
          lastExecutedBy: 'worker-42',
          steps: [],
          stepsHasMore: false,
          reason: 'Invoice provider timed out.',
          nextActions: [{ kind: 'restart', description: 'Run the job again after checking the provider.' }]
        },
        lineage: { ancestors: [], ancestorsHasMore: false, job, steps: [], stepsHasMore: false, activeWait: null, children: [], childrenHasMore: false },
        schedules: [],
        schedulesTotal: 0,
        resultTypeName: 'Billing.InvoiceReceipt',
        workers: [],
        workersTotal: 0
      });
    }
    // A ref that does not parse is the 400 every ref-addressed route answers.
    if (path === 'jobs/not-a-ref/detail') return json({ title: 'Invalid request.', detail: 'jobRef is not a valid job ref.' }, 400);
    if (path === `jobs/${goneJobRef}/detail`) return json({ title: 'Job not found.', status: 404, detail: goneJobHint }, 404);
    if (path === `jobs/${jobRef}/restart` && request.method() === 'POST') {
      if (!options.controls) return json({ title: 'Controls disabled.' }, 404);
      if (options.refuseControls) {
        return json({ title: 'Permission denied.', detail: 'This operation needs the acta.control permission.' }, 403);
      }
      options.onRestart?.();
      return json({ action: 'applied', status: 'ready', version: 4 });
    }
    // Each payload route serves its body whole, as the server does; the detail read carries none. An input update moves
    // the job's version, as the server's does, so the page reads the input again.
    if (path === `jobs/${jobRef}/input` && request.method() === 'PUT') {
      const body = request.postDataJSON() as Record<string, unknown>;
      options.onInputUpdate?.(body);
      if (body.expectedVersion !== jobVersion()) {
        return json({ action: 'version-conflict', status: 'failed', version: jobVersion() }, 409);
      }
      inputUpdates++;
      return json({ action: 'applied', status: 'failed', version: jobVersion() });
    }
    const jsonPayload = (body: unknown) =>
      route.fulfill({
        status: 200,
        contentType: 'application/octet-stream',
        headers: { ...relayed, 'X-Acta-Payload-Format': '1' },
        body: JSON.stringify(body)
      });
    if (path === `jobs/${jobRef}/input`) {
      options.onInputRead?.();
      return jsonPayload({ invoiceId: 42 });
    }
    if (path === `jobs/${jobRef}/result`) {
      options.onResultRead?.();
      return jsonPayload({ sent: true });
    }
    if (path === `jobs/${jobRef}/checkpoints/signal/approval/value`) return jsonPayload({ approved: false });
    if (path === `jobs/${jobRef}/signals/approval` && request.method() === 'POST') return json({ action: 'applied' });
    if (path === `jobs/${jobRef}/signals/approval` && request.method() === 'DELETE') {
      options.onClearSignal?.();
      return json({ action: 'applied', status: 'failed' });
    }

    return json({ title: `No mock for ${request.method()} ${path}` }, 404);
  });
}

test('job investigation: overview to failed job explanation and events', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/');

  await expect(page.getByRole('heading', { name: 'Recent failed jobs' })).toBeVisible();
  await page.getByRole('link', { name: jobRef }).click();
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  await expect(page.getByText('The latest attempt failed in the invoice provider.').first()).toBeVisible();
  await page.locator('#job-activity > summary').click();
  await expect(page.getByRole('heading', { name: 'Timeline' })).toBeVisible();
  await expect(page.getByText('Invoice provider timed out.').first()).toBeVisible();
});

test('stored data opens for an old result link and absent results stay hidden', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${jobRef}?ns=billing&tab=result`);

  await expect(page.getByRole('region', { name: 'Job input' })).toContainText('invoiceId');
  await expect(page.getByRole('region', { name: 'Job result' })).toHaveCount(0);
  await page.locator('#job-activity > summary').click();
  await expect(page.getByRole('heading', { name: 'Timeline' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Result', exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Input', exact: true })).toHaveCount(0);
});

test('a malformed job ref reads as a job not found, with nothing to retry', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs/not-a-ref');

  await expect(page.getByText('Job not-a-ref not found.')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Retry' })).toHaveCount(0);
  await expect(page.getByText('Update failed')).toHaveCount(0);
});

test('a missing job names the ref, then when it was minted and what may have happened', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${goneJobRef}`);

  await expect(page.getByText(`Job ${goneJobRef} not found. ${goneJobHint}`, { exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Retry' })).toHaveCount(0);

  // A 404 with no detail, as for a ref Acta did not mint, keeps the plain line, and the last ref's hint does not follow.
  const randomRef = 'job_3f2b8c1e9d4a4f6b8e7c5a2d1b0f9e8d';
  await page.goto(`/#/jobs/${randomRef}`);
  await expect(page.getByText(`Job ${randomRef} not found.`, { exact: true })).toBeVisible();
});

test("a link addressed to another ledger shows the API's sentence on the job, worker and alert pages, asked once", async ({ page }) => {
  const sent: string[] = [];
  await mockDashboard(page, { controls: false, onRequest: (path) => sent.push(path) });
  const refusal = (ref: string) => `${ref} is addressed to ledger 'zz', and this database is ledger '${ledger}'.`;
  const links = [
    ['jobs', jobRef, 'Job'],
    ['workers', 'wrk_019f9b3508007e4dbfd13d9d20bc81f4', 'Worker'],
    ['alerts', 'alr_019f9b3508007e4dbfd13d9d20bc81f4', 'Alert']
  ] as const;
  for (const [collection, ref, heading] of links) {
    await page.goto(`/#/${collection}/${ref}@zz`);
    await expect(page.getByText(refusal(ref), { exact: true })).toBeVisible();
    await expect(page.getByRole('heading', { level: 1, name: heading, exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Retry' })).toHaveCount(0);
    await expect(page.getByText('Update failed')).toHaveCount(0);
  }
  // The refusal is never retried: each page asked once before it showed the sentence.
  expect(sent.filter((path) => path === `jobs/${jobRef}%40zz/detail`)).toHaveLength(1);
  expect(sent.filter((path) => path === 'workers/wrk_019f9b3508007e4dbfd13d9d20bc81f4%40zz')).toHaveLength(1);
  expect(sent.filter((path) => path === 'alerts/alr_019f9b3508007e4dbfd13d9d20bc81f4%40zz')).toHaveLength(1);

  // A page opened again while its read is cached reads the same sentence, never a not-found.
  await page.goto('/#/jobs?ns=billing');
  await page.goto(`/#/jobs/${jobRef}@zz`);
  await expect(page.getByText(refusal(jobRef), { exact: true })).toBeVisible();
});

test('executions disclosure summarizes the attempt and deep-links expanded', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('.hero-attempt').click();
  await expect(page.getByText('Showing 1 of 1 executions')).toBeVisible();
  await expect(page.locator('#job-executions-section').getByText('125 ms')).toBeVisible();
  await expect(page.getByRole('link', { name: 'wrk_019f9b3508007e4dbfd13d9d20bc81f4' })).toBeVisible();

  await page.goto(`/#/jobs/${jobRef}?ns=billing&tab=executions&execution=1`);
  const walk = page.getByRole('button', { name: 'Walk execution 1 in the timeline' });
  await expect(walk).toBeVisible();
  await walk.click();
  await expect(page.getByRole('heading', { name: 'Timeline' })).toBeVisible();
  await expect(page.getByLabel('Execution')).toHaveValue('1');
});

// A job whose first execution failed in its last step after nine that succeeded, more than a line shows, and whose second
// execution ran that step alone and recorded it. The steps read answers newest first.
const retriedJob = { ...job, status: 'succeeded', executionNumber: 2, failureCount: 0, modifiedAtUtc: '2026-07-14T08:05:00Z' };
const retriedEvents = [
  { ...event, eventId: '92', eventCode: 'job.execution-succeeded', createdAtUtc: '2026-07-14T08:05:00Z', executionNumber: 2, durationMs: 120, message: null, detailsText: null },
  { ...event, eventId: '91', eventCode: 'job.execution-failed', createdAtUtc: '2026-07-14T08:00:00Z', executionNumber: 1, durationMs: 850, message: 'The mail server timed out.', detailsText: '{"reason":"unhandled-exception","to":"ready"}' }
];
// The first name has no hyphen, so only the line's own wrapping breaks it on a phone.
const firstSteps = ['billing.provider.settlement.batch.export.reconcile.nightly.retry', 'book-shipment', 'charge-card', 'issue-invoice', 'reserve-stock', 'print-label', 'schedule-pickup', 'update-ledger', 'notify-warehouse'];
const stepKey = (n: number) => '0197a3c2-5b10-8e4f-9d21-' + String(n).padStart(12, '0');
const sendReceiptKey = stepKey(99);
const retriedSteps = [
  { name: 'send-receipt', status: 'succeeded', failureMessage: null, createdAtUtc: '2026-07-14T07:59:59.900Z', modifiedAtUtc: '2026-07-14T08:04:59.990Z', startedExecutionNumber: 1, recordedExecutionNumber: 2, idempotencyKey: sendReceiptKey },
  ...firstSteps
    .map((name, i) => ({
      name,
      status: 'succeeded',
      failureMessage: null,
      createdAtUtc: `2026-07-14T07:59:59.${200 + i * 50}Z`,
      modifiedAtUtc: `2026-07-14T07:59:59.${210 + i * 50}Z`,
      startedExecutionNumber: 1,
      recordedExecutionNumber: 1,
      idempotencyKey: stepKey(i + 1)
    }))
    .reverse()
];
const retried = { jobRow: retriedJob, jobEvents: retriedEvents, steps: retriedSteps };

test("the timeline lists each execution's steps under its name, from one read, and unfolds a long line", async ({ page }) => {
  const stepReads: URL[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (url.pathname.endsWith(`/api/v1/jobs/${jobRef}/steps`)) stepReads.push(url);
  });
  await mockDashboard(page, { controls: false, ...retried });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.locator('#job-activity > summary').click();

  const first = page.locator('#attempt-1 .timeline-steps');
  const items = first.getByRole('listitem');
  // A closed key card is not drawn, so what an item reads is its drawn text.
  const drawn = { useInnerText: true };
  await expect(first.getByRole('button', { name: '+2 earlier steps' })).toHaveAttribute('aria-expanded', 'false');
  await expect(items).toHaveCount(9);
  // The newest steps stay in view, the one the execution failed in last, beside its error, and it names the execution
  // that recorded it; that execution lists no step of its own.
  await expect(items.nth(1)).toHaveText('charge-card succeeded', drawn);
  await expect(items.last()).toHaveText('send-receipt succeeded · recorded in execution 2', drawn);
  await expect(page.locator('#attempt-2 .timeline-steps')).toHaveCount(0);

  await first.getByRole('button', { name: '+2 earlier steps' }).click();
  await expect(first.getByRole('button', { name: 'show fewer steps' })).toHaveAttribute('aria-expanded', 'true');
  await expect(items).toHaveCount(11);
  await expect(items.nth(1)).toHaveText(`${firstSteps[0]} succeeded`, drawn);
  await expect(items.last()).toHaveText('send-receipt succeeded · recorded in execution 2', drawn);
  await first.getByRole('button', { name: 'show fewer steps' }).click();
  await expect(items).toHaveCount(9);

  // One read of the first page at its largest size, and none again: this job's read does not change.
  expect(stepReads.map((url) => url.search)).toEqual(['?pageSize=100']);
});

test("the steps are read again on a refresh the operator asks for and when the job's read says they may have changed", async ({ page }) => {
  let stepReads = 0;
  page.on('request', (request) => {
    if (new URL(request.url()).pathname.endsWith(`/api/v1/jobs/${jobRef}/steps`)) stepReads++;
  });
  // The mock answers the job and its steps from these at each read.
  const row = { ...retriedJob };
  const steps = [...retriedSteps];
  await mockDashboard(page, { controls: false, ...retried, jobRow: row, steps });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.locator('#job-activity > summary').click();
  await expect(page.locator('#attempt-1 .timeline-steps').getByRole('listitem')).toHaveCount(9);
  const second = page.locator('#attempt-2 .timeline-steps').getByRole('listitem');
  await expect(second).toHaveCount(0);
  const refreshed = async () => {
    const read = page.waitForResponse((response) => new URL(response.url()).pathname.endsWith(`/api/v1/jobs/${jobRef}/detail`));
    await page.getByRole('button', { name: 'Refresh now' }).first().click();
    await read;
  };

  // A refresh reads the steps again though the job read is the same, since a step's start does not touch the job.
  await refreshed();
  await expect.poll(() => stepReads).toBe(2);
  // A moved job read changes the steps read's key too, and its answer replaces the line.
  steps.unshift({
    ...steps[0],
    name: 'archive-order',
    createdAtUtc: '2026-07-14T08:04:59.995Z',
    modifiedAtUtc: '2026-07-14T08:04:59.999Z',
    startedExecutionNumber: 2,
    recordedExecutionNumber: 2,
    idempotencyKey: stepKey(100)
  });
  row.modifiedAtUtc = '2026-07-14T08:06:00Z';
  await refreshed();
  await expect(second).toHaveText(['archive-order succeeded'], { useInnerText: true });
  await expect.poll(() => stepReads).toBe(4);
});

test("a step's name opens its idempotency key in a card below it, by keyboard and by hover, with its copy control", async ({ page }) => {
  await mockDashboard(page, { controls: false, ...retried });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.locator('#job-activity > summary').click();
  const name = page.locator('#attempt-1 .timeline-steps').getByRole('button', { name: 'send-receipt. Show idempotency key.' });
  const card = page.locator('.technical-popover:popover-open');

  await name.focus();
  await page.keyboard.press('Enter');
  await expect(card).toContainText('Idempotency key');
  await expect(card.locator('.mono')).toHaveText(sendReceiptKey);
  await expect(card.getByRole('button', { name: 'Copy idempotency key' })).toBeVisible();
  // The name's target reaches the 24px floor, and the card opens just below it.
  const nameBox = (await name.boundingBox())!;
  const cardBox = (await card.boundingBox())!;
  expect(nameBox.height).toBeGreaterThanOrEqual(24);
  expect(cardBox.y - (nameBox.y + nameBox.height)).toBeGreaterThanOrEqual(0);
  expect(cardBox.y - (nameBox.y + nameBox.height)).toBeLessThan(12);
  await page.keyboard.press('Escape');
  await expect(card).toHaveCount(0);

  await name.hover();
  await expect(card.locator('.mono')).toHaveText(sendReceiptKey);
  await page.mouse.move(0, 0);
  await expect(card).toHaveCount(0);
});

test('a steps line wraps at phone width, with no sideways scroll', async ({ page }) => {
  await page.setViewportSize({ width: 400, height: 844 });
  await mockDashboard(page, { controls: false, ...retried });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.locator('#job-activity > summary').click();
  const first = page.locator('#attempt-1 .timeline-steps');
  await first.getByRole('button', { name: '+2 earlier steps' }).click();
  await expect(first.getByText('billing.provider.settlement.batch.export.reconcile.nightly.retry')).toBeVisible();

  // The shell clips what runs past the screen rather than scrolling, so the line's own right edge is what tells.
  const box = await first.boundingBox();
  expect(box!.x + box!.width).toBeLessThanOrEqual(400 - 16);
  expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
});

test('a steps read that fails draws no line and leaves the timeline as it was', async ({ page }) => {
  let stepFaults = 0;
  page.on('response', (response) => {
    if (new URL(response.url()).pathname.endsWith(`/api/v1/jobs/${jobRef}/steps`)) stepFaults++;
  });
  await mockDashboard(page, { controls: false, ...retried, steps: 'fault' });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.locator('#job-activity > summary').click();

  await expect(page.locator('.rail-code')).toHaveText(['job.execution-failed', 'job.execution-succeeded']);
  // The read and its one retry both answer the fault.
  await expect.poll(() => stepFaults).toBe(2);
  await expect(page.locator('.timeline-steps')).toHaveCount(0);
  await expect(page.locator('#job-timeline .control-message')).toHaveCount(0);
});

test('Focus actions and related links stay accessible across resizing', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', (error) => errors.push(error.message));
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: true });
  await page.goto('/#/jobs/' + jobRef + '?ns=billing');
  await expect(page.getByRole('heading', { name: 'send-invoice', exact: true })).toBeVisible();
  const menu = page.locator('.detail-actions');
  await expect(menu).not.toHaveAttribute('open');
  await expect(page.getByRole('button', { name: 'Run again', exact: true })).toBeVisible();
  await expect(page.getByText('Created', { exact: true })).not.toBeVisible();
  await menu.locator('summary').click();
  await expect(page.getByRole('button', { name: 'Raise signal', exact: true })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(menu).not.toHaveAttribute('open');
  await expect(menu.locator('summary')).toBeFocused();
  await expect(page.getByRole('navigation', { name: 'Related links' }).getByRole('link', { name: 'Definition', exact: true })).toBeVisible();
  await page.setViewportSize({ width: 1440, height: 1000 });
  await menu.locator('summary').click();
  await expect(page.getByRole('button', { name: 'Raise signal', exact: true })).toBeVisible();
  const box = await page.locator('.detail-action-content').boundingBox();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(1440);
  expect(errors).toEqual([]);
});

test('a job without schedules omits the schedules section even for an old link', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs/' + jobRef + '?ns=billing&tab=schedules');
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  await expect(page.locator('#job-schedules')).toHaveCount(0);
});

test('page creation actions share their label, size, and primary styling', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  const styles = [];
  for (const [path, role, name] of [
    ['jobs', 'link', 'Enqueue job'],
    ['calendars', 'button', 'New calendar'],
    ['tenants', 'link', 'Register tenant'],
  ] as const) {
    await page.goto(`/#/${path}?ns=billing`);
    const action = page.getByRole(role, { name, exact: true });
    await expect(action).toBeVisible();
    styles.push(await action.evaluate((element) => {
      const style = getComputedStyle(element);
      return [style.backgroundColor, style.color, style.fontSize, style.fontWeight, style.borderRadius, style.padding];
    }));
  }
  expect(styles[1]).toEqual(styles[0]);
  expect(styles[2]).toEqual(styles[0]);
});

test('a host notice sits in the main pane beside a full-height sidebar, and Retry asks at once', async ({ page }) => {
  let down = false;
  const sent: string[] = [];
  await mockDashboard(page, { controls: false, offline: () => down, onRequest: (path) => sent.push(path) });
  const loaded = new Date('2026-06-01T10:00:00Z');
  await page.clock.install({ time: loaded });
  await page.goto('/#/jobs');
  await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
  // The page's first read is the list of ledgers; every later read of it is the shell's probe.
  const probes = () => sent.filter((path) => path.startsWith('ledgers')).length - 1;
  expect(probes()).toBe(0);
  // The page's timers stop here, so the shell's own probe never fires and every probe counted is Retry's.
  await page.clock.pauseAt(new Date(loaded.getTime() + 20_000));

  down = true;
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  const notice = page.locator('.host-strip');
  await expect(notice).toHaveText(/^Backend offline·Dashboard process is not responding — reconnecting automatically\.\s*Retry$/);
  const placed = await page.evaluate(() => {
    const side = document.querySelector('nav.side')!.getBoundingClientRect();
    const strip = document.querySelector('.host-strip')!.getBoundingClientRect();
    const main = document.querySelector('main')!.getBoundingClientRect();
    const resolved = (colour: string) => {
      const probe = document.createElement('span');
      probe.style.backgroundColor = colour;
      document.body.append(probe);
      const value = getComputedStyle(probe).backgroundColor;
      probe.remove();
      return value;
    };
    return {
      where: {
        sidebarKeepsItsHeight: side.top === 0 && side.bottom === innerHeight,
        noticeBesideTheSidebar: strip.left === side.right && strip.right === innerWidth,
        noticeAboveThePage: strip.top === 0 && strip.bottom === main.top,
      },
      fill: getComputedStyle(document.querySelector('.host-strip')!).backgroundColor,
      wash: resolved('var(--badge-bad-bg)'),
      signal: resolved('var(--bad)'),
    };
  });
  expect(placed.where).toEqual({ sidebarKeepsItsHeight: true, noticeBesideTheSidebar: true, noticeAboveThePage: true });
  // A tint of the signal colour, never the colour itself.
  expect(placed.fill).toBe(placed.wash);
  expect(placed.fill).not.toBe(placed.signal);
  // The words in the freshness control stay short: the notice already states the outage.
  await expect(page.locator('.freshness-label')).toHaveText('Offline · just now');

  await notice.getByRole('button', { name: 'Retry' }).click();
  await expect.poll(probes).toBe(1);
  await expect(notice).toBeVisible();

  down = false;
  await notice.getByRole('button', { name: 'Retry' }).click();
  await expect(notice).toHaveCount(0);
});

test('a backend that takes a request and never answers holds one probe open, and is asked again', async ({ page }) => {
  let down = false;
  let stalled = false;
  let probes = 0;
  let asked = 0;
  let withdrawn = 0;
  // After the page's first read, only the shell's probe reads the list of ledgers.
  await mockDashboard(page, {
    controls: false,
    offline: () => down,
    stalled: () => stalled,
    onRequest: (path) => {
      if (!path.startsWith('ledgers')) return;
      probes++;
      if (stalled) asked++;
    },
  });
  page.on('requestfailed', (request) => {
    if (stalled && new URL(request.url()).pathname.endsWith('/ledgers')) withdrawn++;
  });
  const loaded = new Date('2026-06-01T10:00:00Z');
  await page.clock.install({ time: loaded });
  await page.goto('/#/jobs');
  await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
  // The page's timers stop here, so each probe is one this test asks for.
  await page.clock.pauseAt(new Date(loaded.getTime() + 20_000));
  down = true;
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  const notice = page.locator('.host-strip');
  const retry = notice.getByRole('button', { name: 'Retry' });
  await expect(retry).toBeVisible();

  down = false;
  stalled = true;
  // Each probe withdraws the one before it: of three asked, one is open.
  for (const press of [1, 2, 3]) {
    await retry.click();
    await expect.poll(() => [asked, withdrawn]).toEqual([press, press - 1]);
  }
  // The shell's own timer asks again, and withdraws Retry's last.
  await page.clock.runFor(4_000);
  await expect.poll(() => [asked, withdrawn]).toEqual([4, 3]);

  // So the first probe after the backend answers again clears the notice, with nobody pressing Retry.
  stalled = false;
  await page.clock.runFor(8_000);
  await expect(notice).toHaveCount(0);

  // A second outage is probed from the start again: two seconds in, the shell asks on its own.
  down = true;
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(notice).toBeVisible();
  const before = probes;
  await page.clock.runFor(2_000);
  await expect.poll(() => probes).toBe(before + 1);
});

test('the shell\'s links and footer rows rest muted and answer the pointer, in every theme', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  for (const theme of THEMES) {
    await page.goto(`/#/jobs/${jobRef}?ns=billing`);
    await page.evaluate(
      (chosen) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: chosen })),
      theme
    );
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await expect(page.locator('nav.ctx-trail a')).toBeVisible();
    const tones = await page.evaluate(() => {
      const resolved = (property: 'color' | 'backgroundColor', value: string) => {
        const probe = document.createElement('span');
        probe.style[property] = value;
        document.body.append(probe);
        const colour = getComputedStyle(probe)[property];
        probe.remove();
        return colour;
      };
      return { muted: resolved('color', 'var(--muted)'), ink: resolved('color', 'var(--ink)'), hoverFill: resolved('backgroundColor', 'var(--panel-hover)') };
    });
    const navLink = page.locator('nav.side .side-scroll a:not(.active)').first();
    const crumb = page.locator('nav.ctx-trail a');
    await page.mouse.move(700, 500);
    await expect(navLink, theme).toHaveCSS('color', tones.muted);
    await expect(crumb, theme).toHaveCSS('color', tones.muted);
    await navLink.hover();
    await expect(navLink, theme).toHaveCSS('color', tones.ink);
    await expect(navLink, theme).toHaveCSS('background-color', tones.hoverFill);
    await crumb.hover();
    await expect(crumb, theme).toHaveCSS('color', tones.ink);
    for (const row of [page.getByRole('button', { name: 'Appearance', exact: true }), page.getByRole('button', { name: 'Collapse sidebar' })]) {
      await page.mouse.move(700, 500);
      await expect(row, theme).toHaveCSS('color', tones.muted);
      await row.hover();
      await expect(row, theme).toHaveCSS('background-color', tones.hoverFill);
    }
  }
});

test('on a phone the closed drawer is out of the keyboard\'s way, the open one keeps it, and closing returns focus', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  const open = page.getByRole('button', { name: 'Open navigation' });
  const pagePane = page.locator('.main-pane');

  // At the bare address the Overview is the page, however a namespace picked in the drawer writes its hash: the
  // drawer stays, and its links are still there to take.
  await page.goto('/');
  await open.click();
  await page.locator('nav.side').getByRole('button', { name: 'Namespace: All namespaces' }).click();
  await page.getByRole('option', { name: 'billing' }).click();
  await expect(page).toHaveURL(/#\/\?ns=billing$/);
  await page.locator('nav.side').getByRole('link', { name: 'Jobs', exact: true }).click();
  await expect(page).toHaveURL(/#\/jobs\?ns=billing$/);
  await expect(open).toBeVisible();
  await expect(page.locator('nav.side')).toBeHidden();

  // Closed: Tab goes from the toggle into the page, not into links that are off the screen.
  await open.focus();
  await page.keyboard.press('Tab');
  expect(await page.evaluate(() => document.activeElement?.closest('main') !== null && document.activeElement?.closest('nav.side') === null)).toBe(true);

  // Open: the page behind the drawer takes no focus.
  await open.click();
  await expect(pagePane).toHaveAttribute('inert');
  // A namespace picked in the drawer changes the page's scope and not the page, so the drawer stays.
  await page.locator('nav.side').getByRole('button', { name: 'Namespace: billing' }).click();
  await page.getByRole('option', { name: 'All namespaces' }).click();
  await expect(page).not.toHaveURL(/ns=/);
  await expect(pagePane).toHaveAttribute('inert');
  await page.getByRole('link', { name: 'Workers', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Workers', level: 1 })).toBeVisible();
  await expect(open).toBeFocused();
  await expect(pagePane).not.toHaveAttribute('inert');

  // Search leaves the page from under the open drawer, and the drawer goes with it.
  await open.click();
  await page.keyboard.press('Control+k');
  await page.getByRole('combobox', { name: 'Quick search' }).fill('jobs');
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { name: 'Jobs', level: 1 })).toBeVisible();
  await expect(pagePane).not.toHaveAttribute('inert');
  await expect(open).toBeFocused();

  // The toggle closes it too, and takes focus back from a link in the drawer even where a click moves none.
  await open.click();
  await page.getByRole('link', { name: 'Workers', exact: true }).focus();
  await page.locator('.mobile-nav-toggle').evaluate((toggle: HTMLElement) => toggle.click());
  await expect(pagePane).not.toHaveAttribute('inert');
  await expect(open).toBeFocused();

  // A window that grows past the phone layout has no drawer left to close.
  await open.click();
  await expect(pagePane).toHaveAttribute('inert');
  await page.setViewportSize({ width: 1280, height: 844 });
  await expect(pagePane).not.toHaveAttribute('inert');
});

test('a page longer than the window scrolls inside its pane, and the window stays still', async ({ page }) => {
  await mockDashboard(page, { controls: true, quarantined: [...quarantinedRows], alerts: [alertRow], schedules: [scheduleRow(30_000)] });
  for (const [width, height] of [[1280, 600], [390, 600]]) {
    await page.setViewportSize({ width, height });
    await page.goto('/');
    await expect(page.getByRole('heading', { name: 'Outbox relays' })).toBeVisible();
    const scrolls = await page.evaluate(() => {
      const pane = document.querySelector('main')!;
      return { pane: pane.scrollHeight > pane.clientHeight, windowBy: document.documentElement.scrollHeight - innerHeight };
    });
    expect(scrolls, `at ${width}px`).toEqual({ pane: true, windowBy: 0 });
    await page.mouse.move(width - 60, 300);
    await page.mouse.wheel(0, 300);
    await expect.poll(() => page.evaluate(() => [document.querySelector('main')!.scrollTop > 0, scrollY]), `at ${width}px`).toEqual([true, 0]);
  }
});

test('the context row links a detail to its list, opens Search, and scrolls away with the page', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 500 });
  await mockDashboard(page, { controls: true });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();

  const scrolled = await page.evaluate(() => {
    const main = document.querySelector('main')!;
    const row = document.querySelector('.ctx-bar')!;
    const before = row.getBoundingClientRect().top;
    main.scrollTop = 200;
    return { by: main.scrollTop, rowMovedBy: before - row.getBoundingClientRect().top };
  });
  expect(scrolled.by).toBeGreaterThan(0);
  expect(scrolled.rowMovedBy).toBe(scrolled.by);
  await page.evaluate(() => (document.querySelector('main')!.scrollTop = 0));

  await page.getByRole('button', { name: 'Search Ctrl K' }).click();
  await expect(page.getByRole('combobox', { name: 'Quick search' })).toBeFocused();
  await page.keyboard.press('Escape');

  const list = page.getByRole('navigation', { name: 'Breadcrumb' }).getByRole('link', { name: 'Jobs' });
  await expect(list).toHaveAttribute('href', '#/jobs?ns=billing');
  await list.click();
  await expect(page.getByRole('heading', { name: 'Jobs', exact: true })).toBeVisible();
  // A list is no one's detail: its row holds Search alone.
  await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Search Ctrl K' })).toBeVisible();
});

test('on a phone the context row starts beside the navigation toggle and keeps Search in reach', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();

  const toggle = (await page.getByRole('button', { name: 'Open navigation' }).boundingBox())!;
  const chip = (await page.locator('.mode-chip').boundingBox())!;
  const search = (await page.getByRole('button', { name: 'Search', exact: true }).boundingBox())!;
  expect(chip.x).toBeGreaterThanOrEqual(toggle.x + toggle.width);
  expect(search.x + search.width).toBeLessThanOrEqual(390);
  expect(Math.min(search.width, search.height)).toBeGreaterThanOrEqual(24);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test('a linked reference rests in neutral ink and takes the accent under the pointer, in every theme', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  for (const theme of THEMES) {
    await page.goto('/#/jobs?ns=billing');
    await page.evaluate(
      (chosen) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: chosen })),
      theme
    );
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    const ref = page.locator('table.data a.jobref').first();
    await expect(ref).toBeVisible();
    const colours = await ref.evaluate((link) => {
      const cell = link.closest('td')!;
      const probe = document.createElement('span');
      probe.style.color = 'var(--accent)';
      document.body.append(probe);
      const accent = getComputedStyle(probe).color;
      probe.remove();
      return {
        digits: getComputedStyle(link.querySelector('.ref-tail')!).color,
        cell: getComputedStyle(cell).color,
        jobName: getComputedStyle(cell.parentElement!.querySelector('a:not(.jobref)')!).color,
        accent,
      };
    });
    expect(colours.digits, theme).toBe(colours.cell);
    expect(colours.digits, theme).not.toBe(colours.jobName);
    await ref.hover();
    await expect(ref.locator('.ref-tail'), theme).toHaveCSS('color', colours.accent);
  }
});

test('the phone drawer dims the page behind it and closes from beside the brand, in every theme', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  for (const theme of THEMES) {
    await page.goto('/#/jobs?ns=billing');
    await page.evaluate(
      (chosen) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: chosen })),
      theme
    );
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    await page.getByRole('button', { name: 'Open navigation' }).click();
    // The drawer slides in; it is measured where it comes to rest.
    await expect(page.locator('nav.side')).toHaveCSS('transform', 'none');
    expect(await page.evaluate(() => {
      const toggle = document.querySelector('.mobile-nav-toggle')!;
      const brand = document.querySelector('nav.side .brand')!.getBoundingClientRect();
      const box = toggle.getBoundingClientRect();
      return {
        pageDimmed: getComputedStyle(document.querySelector('.nav-scrim')!).backgroundColor !== 'rgba(0, 0, 0, 0)',
        toggleBacked: getComputedStyle(toggle).backgroundColor !== 'rgba(0, 0, 0, 0)',
        toggleClearOfBrand: box.left >= brand.right || box.top >= brand.bottom,
        toggleOnScreen: box.right <= innerWidth,
      };
    }), theme).toEqual({ pageDimmed: true, toggleBacked: true, toggleClearOfBrand: true, toggleOnScreen: true });
    await page.getByRole('button', { name: 'Close navigation' }).first().click();
    await expect(page.getByRole('button', { name: 'Open navigation' })).toBeVisible();
  }
});

test('the collapsed sidebar keeps appearance accessible by name', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  await page.getByRole('button', { name: 'Collapse sidebar' }).click();
  await expect(page.getByRole('button', { name: 'Expand sidebar' })).toBeVisible();
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await expect(page.getByRole('dialog', { name: 'Appearance' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('button', { name: 'Appearance', exact: true })).toBeFocused();
});

test('large-text mobile confirmation stays above navigation and inside the viewport', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 568 });
  await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'triglav', textSize: 'large' })));
  await mockDashboard(page, { controls: true });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await page.getByRole('button', { name: 'Run again', exact: true }).click();
  const dialog = page.getByRole('dialog');
  const box = await dialog.boundingBox();
  expect(box!.x).toBeGreaterThanOrEqual(16);
  expect(box!.y).toBeGreaterThanOrEqual(16);
  expect(box!.x + box!.width).toBeLessThanOrEqual(304);
  expect(box!.y + box!.height).toBeLessThanOrEqual(552);
  expect(await page.evaluate(() => !!document.elementFromPoint(26, 26)?.closest('.confirm-overlay'))).toBe(true);
  await expect(dialog.getByRole('heading', { name: 'Run this job again?' })).toBeVisible();
  await expect(dialog.getByRole('button', { name: 'Keep as is' })).toBeVisible();
});

test('events feed reads a linked job\'s events and shows their subject, message, and details', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  const feedRequest = page.waitForRequest((request) => new URL(request.url()).pathname.endsWith('/api/v1/events'));
  await page.goto(`/#/events?ns=billing&jobRef=${jobRef}`);

  expect(new URL((await feedRequest).url()).searchParams.get('jobRef')).toBe(jobRef);
  // The message and the details share one cell, which ends in an ellipsis and opens in full in its card.
  const details = page.locator('table.data').getByRole('button', { name: /^Show full details/ });
  await expect(details).toContainText('Invoice provider timed out. {"reason":"unhandled-exception"}');
  await details.click();
  await expect(page.locator('.technical-popover:popover-open').getByRole('button', { name: 'Copy details' })).toBeVisible();
  await expect(page.getByRole('link', { name: jobRef })).toBeVisible();
});

test('events feed links an alert by its ref, names a definition by its path, and a job whose row is gone by its kind and id', async ({ page }) => {
  const alertRef = 'alr_019f9b3508007e4dbfd13d9d20bc81f4';
  const quiet = { jobRef: null, workerRef: null, executionNumber: null, durationMs: null, message: null, detailsText: null };
  await mockDashboard(page, {
    controls: false,
    feedEvents: [
      { ...event, ...quiet, eventId: '9007199254740994', eventCode: 'alert.acknowledged', entity: 'alert', entityId: '9007199254740993', subject: alertRef },
      { ...event, ...quiet, eventId: '9007199254740993', eventCode: 'definition.overrides-updated', entity: 'definition', entityId: '12', subject: 'billing/send-invoice' },
      { ...event, ...quiet, eventId: '9007199254740992', eventCode: 'job.execution-succeeded', entityId: '9007199254740993', subject: null }
    ]
  });
  await page.goto('/#/events?ns=billing');

  const subjects = page.locator('table.data td[data-label="Subject"]');
  await expect(subjects).toHaveCount(3);
  await expect(subjects.nth(0).getByRole('link', { name: alertRef })).toHaveAttribute('href', new RegExp(`alerts/${alertRef}`));
  await expect(subjects.nth(1).getByRole('button', { name: 'billing/send-invoice. Show full subject.' })).toHaveText('billing/send-invoice');
  await expect(subjects.nth(2)).toHaveText('job #9007199254740993');
});

test('a long event subject ends in an ellipsis on its row and opens in full in its card, so the table fits at 1440 px', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const subject = 'billing/' + 'quarter-end-close.ledger-reconciliation.settlement-window.'.repeat(3).slice(0, 152);
  await mockDashboard(page, {
    controls: false,
    feedEvents: [
      { ...event, eventId: '91', eventCode: 'calendar.published', entity: 'calendar', entityId: '7', subject, jobName: null, jobRef: null, workerRef: null, executionNumber: null, durationMs: null, actor: 'marko', message: 'Published version 3 of the quarter-end calendar for the settlement window.', detailsText: '{"version":"3","reason":"the auditors moved the settlement window by one business day"}' },
      { ...event, subject: jobAddress, jobRef: jobAddress }
    ]
  });
  await page.goto('/#/events?ns=billing');

  expect(subject).toHaveLength(160);
  const wrap = page.locator('.table-wrap');
  const value = wrap.getByRole('button', { name: `${subject}. Show full subject.` });
  await expect(value).toHaveText(subject);
  expect(await value.evaluate((element) => element.scrollWidth > element.clientWidth)).toBe(true);
  expect(await wrap.evaluate((element) => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
  await value.click();
  const card = page.locator('.technical-popover:popover-open');
  await expect(card).toContainText('Subject');
  await expect(card).toContainText(subject);
  await page.keyboard.press('Escape');

  // The addressed job's subject keeps its compact label, no wider than a bare one's, and links by the whole address.
  const ref = wrap.getByRole('link', { name: jobAddress, exact: true });
  await expect(ref).toHaveAttribute('href', `#/jobs/${jobAddress}?ns=billing`);
  await expect(ref.locator('.ref-tail')).toHaveText('158384a3');
  expect(await ref.locator('.ref-ledger').evaluate((element) => element.getBoundingClientRect().width)).toBe(0);
});

test('the Permanent jobs view lists jobs by the permanent kind code', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs?ns=billing');
  const listRequest = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/jobs') && url.searchParams.has('kind');
  });

  const nav = page.getByRole('link', { name: 'Permanent jobs' });
  await nav.click();

  expect(new URL((await listRequest).url()).searchParams.get('kind')).toBe('permanent');
  await expect(page.getByRole('heading', { name: 'Permanent jobs' })).toBeVisible();
  await expect(nav).toHaveClass(/active/);
});

test('on a host with one namespace, the job name filter needs no scope', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');

  const nameFilter = page.getByLabel('Job name');
  await expect(nameFilter).toBeEnabled();
  const filtered = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/jobs') && url.searchParams.get('jobName') === 'send-invoice';
  });
  await nameFilter.fill('send-invoice');
  await nameFilter.press('Enter');

  expect(new URL((await filtered).url()).searchParams.get('jobNamespace')).toBe('billing');
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
});

// The job name of every jobs (or schedules) list read the page sends; null for a read that filters on none.
function jobNameReads(page: Page, list = 'jobs'): (string | null)[] {
  const names: (string | null)[] = [];
  page.on('request', (request) => {
    const url = new URL(request.url());
    if (url.pathname.endsWith('/api/v1/' + list) && request.method() === 'GET') names.push(url.searchParams.get('jobName'));
  });
  return names;
}

test('a reloaded job name filter on a one-namespace host never lists every job', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  const reads = jobNameReads(page);
  const filtered = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/jobs') && url.searchParams.get('jobName') === 'send-invoice';
  });
  await page.goto('/#/jobs?jobName=send-invoice');

  expect(new URL((await filtered).url()).searchParams.get('jobNamespace')).toBe('billing');
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
  expect(reads).not.toContain(null);

  const lookup = page.waitForRequest((request) => new URL(request.url()).pathname.endsWith('/api/v1/jobs/by-idempotency-key'));
  await page.getByRole('button', { name: /^Filters/ }).click();
  await page.getByLabel('Idempotency key').fill('invoice-42');
  await page.getByLabel('Idempotency key').press('Enter');
  expect(new URL((await lookup).url()).searchParams.get('jobNamespace')).toBe('billing');
});

test('a reloaded job name filter with several namespaces and no scope asks for one', async ({ page }) => {
  await mockDashboard(page, { controls: false, namespaces: ['billing', 'shipping'] });
  const reads = jobNameReads(page);
  await page.goto('/#/jobs?jobName=send-invoice');

  await expect(page.getByText('Select a namespace scope to filter by job name')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
  expect(reads).toEqual([]);

  await page.getByRole('button', { name: /^Filters/ }).click();
  await page.getByLabel('Idempotency key').fill('invoice-42');
  await page.getByLabel('Idempotency key').press('Enter');
  await expect(page.getByText('Select a namespace scope to look up an idempotency key.')).toBeVisible();
});

test('on a host with one namespace, the schedules job name filter needs no scope', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/schedules');

  const nameFilter = page.getByLabel('Job name');
  await expect(nameFilter).toBeEnabled();
  const filtered = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/schedules') && url.searchParams.get('jobName') === 'send-invoice';
  });
  await nameFilter.fill('send-invoice');
  await nameFilter.press('Enter');

  expect(new URL((await filtered).url()).searchParams.get('jobNamespace')).toBe('billing');
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
});

test('a reloaded schedules job name filter on a one-namespace host never lists every schedule', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  const reads = jobNameReads(page, 'schedules');
  const filtered = page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/schedules') && url.searchParams.get('jobName') === 'send-invoice';
  });
  await page.goto('/#/schedules?jobName=send-invoice');

  expect(new URL((await filtered).url()).searchParams.get('jobNamespace')).toBe('billing');
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
  expect(reads).not.toContain(null);
});

test('a reloaded schedules job name filter with several namespaces and no scope asks for one', async ({ page }) => {
  await mockDashboard(page, { controls: false, namespaces: ['billing', 'shipping'] });
  const reads = jobNameReads(page, 'schedules');
  await page.goto('/#/schedules?jobName=send-invoice');

  await expect(page.getByText('Select a namespace scope to filter by job name')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
  await expect(page.getByLabel('Job name')).toBeDisabled();
  expect(reads).toEqual([]);
});

test('quick search finds definitions by fragment and jumps to a pasted job ref', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/');

  await page.keyboard.press('Control+k');
  const input = page.getByRole('combobox', { name: 'Quick search' });
  await expect(input).toBeFocused();

  await input.fill('send');
  await expect(page.getByRole('option', { name: /send-invoice/ })).toBeVisible();

  await input.fill(jobRef);
  await page.keyboard.press('Enter');
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
});

test("quick search's prefix chips fill the field from the keyboard as from the pointer", async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/');
  await page.keyboard.press('Control+k');
  const input = page.getByRole('combobox', { name: 'Quick search' });
  const chip = (name: string) => page.getByRole('dialog', { name: 'Quick search' }).getByRole('button', { name, exact: true });

  await chip('ns:').focus();
  await page.keyboard.press('Enter');
  await expect(input).toHaveValue('ns:');
  await expect(input).toBeFocused();

  await input.fill('');
  await chip('tag:').click();
  await expect(input).toHaveValue('tag:');
  await expect(input).toBeFocused();
});

test("quick search's field keeps Home and End for its caret", async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/');
  await page.keyboard.press('Control+k');
  const input = page.getByRole('combobox', { name: 'Quick search' });
  const selection = () => input.evaluate((input: HTMLInputElement) => [input.selectionStart, input.selectionEnd]);

  await input.fill('send');
  await page.keyboard.press('Home');
  expect(await selection()).toEqual([0, 0]);
  await page.keyboard.press('Shift+End');
  expect(await selection()).toEqual([0, 4]);
});

test("on a named ledger a job's address keeps the compact label, copies whole, and opens the job by the address", async ({ page }) => {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  const addressed = { ...job, jobRef: jobAddress };
  const bareRow = { ...job, jobRef: goneJobRef, jobName: 'print-label' };
  const sent: string[] = [];
  await mockDashboard(page, { controls: false, jobs: [addressed, bareRow], jobRow: addressed, jobEvents: [{ ...event, subject: jobAddress, jobRef: jobAddress }], onRequest: (path) => sent.push(path) });
  await page.goto('/#/jobs?ns=billing');

  // The label is the tag and the last digits, as wide as a bare ref's; the ledger name takes no room.
  const ref = page.getByRole('link', { name: jobAddress, exact: true });
  await expect(ref.locator('.ref-tail')).toHaveText('158384a3');
  const width = async (link: typeof ref) => (await link.boundingBox())!.width;
  expect(await width(ref)).toBeCloseTo(await width(page.getByRole('link', { name: goneJobRef, exact: true })), 0);
  const row = page.getByRole('row').filter({ has: ref });
  await row.hover();
  await row.getByRole('button', { name: 'Copy ref' }).click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(jobAddress);

  await ref.click();
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  expect(new URL(page.url()).hash).toBe(`#/jobs/${jobAddress}?ns=billing`);
  expect(sent).toContain(`jobs/${jobRef}%40${ledger}/detail`);
  const reference = page.locator('.entity-summary .jobref');
  await expect(reference).toHaveAccessibleName(`Show full reference ${jobAddress}`);
  await expect(reference.locator('.ref-tail')).toHaveText('158384a3');
  await reference.focus();
  await page.keyboard.press('Enter');
  const card = page.locator('.technical-popover:popover-open');
  await expect(card).toContainText(jobAddress);
  await card.getByRole('button', { name: 'Copy full reference' }).click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(jobAddress);
});

test('the workers list says which live worker is not on the namespace\'s deployed version', async ({ page }) => {
  // One worker on the deployed version, one live on an earlier build, and one of that build already stopped.
  await mockDashboard(page, {
    controls: false,
    workers: [
      workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active'),
      workerRow('wrk_01a1b27e82e87edfb219e2785be47302', '1.6.1+b81d04e', 'active'),
      workerRow('wrk_01a1b27e82e87edfb219e2785be47303', '1.6.1+b81d04e', 'stopped')
    ]
  });
  await page.goto('/#/workers?ns=billing');

  const note = page.getByText('not current');
  await expect(note).toHaveCount(1);
  await expect(note).toHaveAttribute('title', 'This namespace is deployed at 1.6.2+5c0ffee');
});

test('a live worker the server judges stale reads as stale on its page, not as healthy', async ({ page }) => {
  const worker = { ...workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active'), stale: true };
  await mockDashboard(page, { controls: false, workers: [worker] });
  await page.goto(`/#/workers/${worker.workerRef}?ns=billing`);

  const health = page.getByRole('region', { name: 'Worker health' });
  await expect(health.getByRole('heading', { name: 'Active but stale' })).toBeVisible();
  await expect(health).toContainText('No heartbeat within the lease window, so its jobs can be reclaimed.');
  await expect(health).not.toContainText('Active and healthy');
});

test('a build version with its whole commit hash ends in an ellipsis on a worker\'s row and opens in full in its card', async ({ page }) => {
  const built = '1.0.0+f0f1ed05d3c18817a367129bbfe024e9abaa5de1';
  // A host and a namespace of ordinary length, at a window where the version's start fits and much more of it would not.
  const worker = { ...workerRow('wrk_01a1b27e82e87edfb219e2785be47301', built, 'active'), hostName: 'DESKTOP-MVKQH5M', jobNamespace: 'dashboard-sample' };
  await page.setViewportSize({ width: 1250, height: 900 });
  await mockDashboard(page, { controls: false, workers: [worker] });
  await page.goto('/#/workers');

  const version = page.getByRole('button', { name: `${built}. Show full version.` });
  await expect(version).toBeVisible();
  const row = () => version.evaluate((value) => {
    const wrap = value.closest('.table-wrap')!;
    return { clipped: value.scrollWidth > value.clientWidth, sideways: wrap.scrollWidth - wrap.clientWidth };
  });
  // In a face wider than Windows' the other columns need more than that window: it takes the room they ask for, and the
  // version still asks for none beyond its start.
  const wider = (await row()).sideways;
  if (wider > 0) await page.setViewportSize({ width: 1250 + wider, height: 900 });
  expect(await row()).toEqual({ clipped: true, sideways: 0 });
  await version.click();
  await expect(page.getByRole('note').filter({ hasText: built })).toBeVisible();
});

test('safe single-job control sends exactly one restart request', async ({ page }) => {
  let restartRequests = 0;
  await mockDashboard(page, { controls: true, onRestart: () => restartRequests++ });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.getByRole('button', { name: 'Run again' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText(/External side effects.*may be repeated/)).toBeVisible();
  await dialog.getByLabel(/Reason \(required/).fill('Provider recovered; operator retry.');
  await dialog.getByRole('button', { name: 'Run again' }).click();

  await expect(page.getByText('Restart applied.')).toBeVisible();
  expect(restartRequests).toBe(1);
});

const approvalSignal = {
  kind: 'signal',
  name: 'approval',
  status: 'set',
  dueAtUtc: null,
  valueFormatId: 1,
  valueByteLength: 18,
  createdAtUtc: '2026-07-14T07:56:00Z',
  modifiedAtUtc: '2026-07-14T07:57:00Z'
};

test("a finished job's signal clears after its confirmation", async ({ page }) => {
  let clears = 0;
  await mockDashboard(page, { controls: true, checkpoints: [approvalSignal], onClearSignal: () => clears++ });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('#job-data > summary').click();
  await page.getByRole('button', { name: 'Clear signal approval' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText(/run the job again, then raise it/)).toBeVisible();
  await dialog.getByRole('button', { name: 'Clear signal' }).click();

  await expect(page.getByText('Signal cleared.')).toBeVisible();
  expect(clears).toBe(1);
});

test('a reader sees no Clear action on a signal', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read'], checkpoints: [approvalSignal] });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('#job-data > summary').click();
  await expect(page.getByRole('table', { name: 'Job checkpoints' })).toBeVisible();
  await expect(page.getByRole('button', { name: /^Clear signal/ })).toHaveCount(0);
});

test("a checkpoint's value is read only when its row is opened", async ({ page }) => {
  const reads: string[] = [];
  await mockDashboard(page, {
    controls: false,
    checkpoints: [approvalSignal],
    onRequest: (path) => {
      if (path.endsWith('/value')) reads.push(path);
    }
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('#job-data > summary').click();
  const table = page.getByRole('table', { name: 'Job checkpoints' });
  await expect(table.getByText('json, 18 B')).toBeVisible();
  // The row offers its download before anything is read; offering it costs no request.
  await expect(table.getByRole('button', { name: 'Download signal approval' })).toHaveAttribute(
    'data-download',
    `${jobRef}-signal-approval.json`
  );
  expect(reads).toHaveLength(0);
  await table.locator('summary').click();
  await expect(table.getByText('"approved": false')).toBeVisible();
  expect(reads).toEqual([`jobs/${jobRef}/checkpoints/signal/approval/value`]);
});

test('the input, the result, and a checkpoint value are each read from their own route', async ({ page }) => {
  const done = { ...job, status: 'succeeded', resultFormatId: 1, resultByteLength: 13 };
  await mockDashboard(page, { controls: false, jobRow: done, checkpoints: [approvalSignal] });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  const result = page.getByRole('region', { name: 'Job result' });
  await expect(result).toContainText('"sent": true');
  await expect(result.getByRole('button', { name: 'Download result' })).toHaveAttribute('data-download', `${jobRef}-result.json`);
  await page.locator('#job-data > summary').click();
  await expect(page.getByRole('region', { name: 'Job input' })).toContainText('"invoiceId": 42');
  const table = page.getByRole('table', { name: 'Job checkpoints' });
  await table.locator('summary').click();
  await expect(table.getByText('"approved": false')).toBeVisible();
});

test('a payload whose job is gone by the time it is read says the job is not found, then what may have happened', async ({ page }) => {
  const done = { ...job, status: 'succeeded', resultFormatId: 1, resultByteLength: 13 };
  await mockDashboard(page, { controls: false, jobRow: done });
  const hint = notFoundHint('2026-07-25T21:36:12.104Z');
  await page.route(`**/api/v1/jobs/${jobRef}/result`, (route) =>
    route.fulfill({ status: 404, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Job not found.', status: 404, detail: hint }) })
  );
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await expect(page.getByRole('region', { name: 'Job result' }).getByRole('alert')).toContainText(`Job not found. ${hint}`);
});

test('a payload over the display limit states its size and offers its download without being read', async ({ page }) => {
  let resultReads = 0;
  const large = { ...job, status: 'succeeded', resultFormatId: 2, resultByteLength: 12 * 1048576 };
  await mockDashboard(page, { controls: false, jobRow: large, onResultRead: () => resultReads++ });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  const result = page.getByRole('region', { name: 'Job result' });
  await expect(result).toContainText('Payload is 12.0 MB; too large to display.');
  const button = result.getByRole('button', { name: 'Download result' });
  expect(resultReads).toBe(0);

  // The download reads the route once and saves its answer under the name the button states.
  const [download] = await Promise.all([page.waitForEvent('download'), button.click()]);
  expect(download.suggestedFilename()).toBe(`${jobRef}-result.bin`);
  expect(resultReads).toBe(1);
});

test('an input is read when its disclosure opens, edited as a compare-and-set, and a larger one is not editable here', async ({ page }) => {
  let inputReads = 0;
  const updates: Record<string, unknown>[] = [];
  const otherWrites = { count: 0 };
  await mockDashboard(page, {
    controls: true,
    jobRow: { ...job, version: 7 },
    onInputRead: () => inputReads++,
    onInputUpdate: (body) => updates.push(body),
    otherWrites
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  expect(inputReads).toBe(0);

  await page.locator('#job-data > summary').click();
  const input = page.getByRole('region', { name: 'Job input' });
  await expect(input).toContainText('"invoiceId": 42');
  expect(inputReads).toBe(1);
  await input.getByRole('button', { name: 'Edit' }).click();
  const editor = input.getByRole('textbox', { name: 'Payload editor' });
  await editor.fill('{"invoiceId": 43}');

  // Another write moves the job while the draft is open: the page reads the input again and the draft stays.
  otherWrites.count = 1;
  await page.getByRole('button', { name: 'Refresh now' }).click();
  await expect.poll(() => inputReads).toBe(2);
  await expect(editor).toHaveValue('{"invoiceId": 43}');

  // The draft started from version 7, so its save is refused and the draft stays open.
  await input.getByRole('button', { name: 'Save' }).click();
  await expect(input.getByText(/version conflict/)).toBeVisible();
  await expect(editor).toHaveValue('{"invoiceId": 43}');
  expect(updates.map((body) => body.expectedVersion)).toEqual([7]);

  // Edited again from the current input, the save names version 8 and applies.
  await input.getByRole('button', { name: 'Cancel' }).click();
  await input.getByRole('button', { name: 'Edit' }).click();
  await editor.fill('{"invoiceId": 44}');
  await input.getByRole('button', { name: 'Save' }).click();
  await expect(input.getByText(/Input updated.*Steps already recorded keep their results\./)).toBeVisible();
  expect(updates.map((body) => body.expectedVersion)).toEqual([7, 8]);
  expect(updates[1]!.input).toEqual({ json: { invoiceId: 44 } });
  await expect.poll(() => inputReads).toBe(3);

  await page.unroute('**/api/v1/**');
  inputReads = 0;
  await mockDashboard(page, { controls: true, jobRow: { ...job, inputByteLength: 300 * 1024 }, onInputRead: () => inputReads++ });
  await page.reload();
  await page.locator('#job-data > summary').click();
  await expect(input).toContainText('This input is too large to edit here.');
  await expect(input.getByRole('button', { name: 'Edit' })).toHaveCount(0);
  expect(inputReads).toBe(0);
});

// A system job's signals are commands it has yet to apply, so the server refuses their clear and the panel offers none.
test("a system job's signal carries no Clear action", async ({ page }) => {
  await mockDashboard(page, { controls: true });
  const outbox = { ...job, kind: 'permanent', status: 'idle', jobName: 'sys.outbox', version: 1 };
  await routeJobDetail(page, outbox, {
    checkpoints: { items: [{ ...approvalSignal, name: 'outbox.requeue' }], nextCursor: null, hasMore: false, totalCount: 1 }
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('#job-data > summary').click();
  await expect(page.getByRole('table', { name: 'Job checkpoints' })).toBeVisible();
  await expect(page.getByRole('button', { name: /^Clear signal/ })).toHaveCount(0);
});

test('a signal raised from the job page is posted to the job', async ({ page }) => {
  await openJob(page);

  await page.locator('.detail-actions > summary').click();
  await page.getByRole('button', { name: 'Raise signal' }).click();
  await page.getByLabel('Signal name').fill('approval');
  const signal = page.waitForRequest((request) => request.url().endsWith(`/jobs/${jobRef}/signals/approval`));
  await page.getByRole('button', { name: 'Send signal' }).click();
  await signal;

  // What the action did is said beside the state, and stays there once the menu is closed.
  await page.getByRole('region', { name: 'Job status' }).click();
  await expect(page.locator('.detail-actions')).not.toHaveAttribute('open');
  await expect(page.locator('.control-message')).toHaveText('Signal applied.');
  await expect(page.getByRole('region', { name: 'Job status' }).locator('.control-message')).toHaveCount(1);
});

test('a refused control reads the caller\'s permissions again', async ({ page }) => {
  let capabilityReads = 0;
  await mockDashboard(page, {
    controls: true,
    refuseControls: true,
    onRequest: (path) => {
      if (path === 'capabilities') capabilityReads++;
    }
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.getByRole('button', { name: 'Run again' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel(/Reason \(required/).fill('Provider recovered; operator retry.');
  const before = capabilityReads;
  await dialog.getByRole('button', { name: 'Run again' }).click();

  await expect(page.getByText('This operation needs the acta.control permission.')).toBeVisible();
  await expect.poll(() => capabilityReads).toBeGreaterThan(before);
});

test('the outbox panel keeps its actions inside the panel, and a discard deletes the rows its dialog listed', async ({ page }) => {
  const [reviewedA, reviewedB, arrived] = quarantinedRows;
  const quarantined = [reviewedA, reviewedB];
  await mockDashboard(page, { controls: true, quarantined });
  await page.goto('/');

  const panel = page.locator('.panel').filter({ has: page.getByRole('heading', { name: 'Outbox relays' }) });
  const discard = panel.getByRole('button', { name: 'Discard', exact: true });
  // The last tick reads as an age, as every other instant on the page does.
  await expect(panel.locator('td.tick')).toContainText('ago');
  // Narrow, the table sizes itself; wide, the Overview's shared column grid applies to the other panels.
  for (const width of [1280, 1800]) {
    await page.setViewportSize({ width, height: 720 });
    const panelBox = (await panel.boundingBox())!;
    const buttonBox = (await discard.boundingBox())!;
    expect(buttonBox.x + buttonBox.width).toBeLessThanOrEqual(panelBox.x + panelBox.width);
  }

  await discard.click();
  const dialog = page.getByRole('dialog');
  // A third row is quarantined while the dialog is open: the relay applies the command to a quarantine of three.
  quarantined.push(arrived);
  await dialog.getByLabel(/Reason \(optional/).fill('The producer is retired.');
  await dialog.getByLabel(/to confirm/).fill('billing');
  await dialog.getByRole('button', { name: 'Discard 2 quarantined rows' }).click();

  await expect(page.getByText('Outbox discard accepted; the next relay pass applies it.')).toBeVisible();
  expect(quarantined).toEqual([arrived]);
});

test('calendar catalog: list to a draft version, the week bars and the forecast diff', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/calendars?ns=billing');

  await expect(page.getByRole('link', { name: 'office-hours', exact: true })).toBeVisible();
  await expect(page.getByText('shared', { exact: true })).toBeVisible();
  await page.getByRole('link', { name: 'office-hours', exact: true }).click();

  await expect(page.getByRole('heading', { name: 'Version 2 definition' })).toBeVisible();
  await expect(page.getByRole('group', { name: 'Weekly hours' })).toBeVisible();
  await expect(page.getByLabel('Monday: 8h')).toBeVisible();
  await expect(page.getByLabel('Saturday: closed')).toBeVisible();
  // A saved version reads as bars and text: no form field until a new draft opens one.
  const definition = page.getByRole('region', { name: 'Definition' });
  await expect(definition.getByText('09:00 to 17:00').first()).toBeVisible();
  await expect(definition.locator('input, select, textarea')).toHaveCount(0);
  await expect(page.getByRole('button', { name: /Publish version/ })).toHaveCount(0);

  await page.getByRole('link', { name: 'v3 draft' }).click();
  await expect(page.getByRole('heading', { name: 'Version 3 definition' })).toBeVisible();
  await expect(page.getByLabel('Saturday: 3h')).toBeVisible();
  await expect(page.getByText('Version 3 beside current version 2')).toBeVisible();
  await expect(page.getByText('1 added')).toBeVisible();
  // The window the draft adds says so in a word, which a screen reader gets too; the tint has no bar on its edge.
  const added = page.locator('.preview-runs li.added');
  expect((await added.locator('.preview-run-mark').boundingBox())!.width).toBeGreaterThan(20);
  await expect(added).toMatchAriaSnapshot('- listitem: /added$/');
  expect(await added.evaluate((row) => [getComputedStyle(row).borderLeftWidth, getComputedStyle(row).backgroundColor !== 'rgba(0, 0, 0, 0)'])).toEqual(['0px', true]);
  await page.locator('.focus-disclosure').filter({ has: page.locator('summary', { hasText: 'Bound schedules' }) }).locator('summary').first().click();
  await expect(page.getByRole('link', { name: 'billing/send-invoice/nightly' })).toBeVisible();
});

test('a window the draft drops is struck through in the current version\'s column, and its word is not', async ({ page }) => {
  await scanned.find(([, state]) => state === 'a draft calendar version that drops a window')![2](page);
  const removed = page.locator('.preview-runs li.removed');
  await expect(removed).toMatchAriaSnapshot('- listitem: /removed$/');
  const struck = (part: string) => removed.locator(part).evaluate((node) => getComputedStyle(node).textDecorationLine);
  expect([await struck('.preview-run-time'), await struck('.preview-run-mark')]).toEqual(['line-through', 'none']);
});

test('a calendar nobody has published marks no window of its forecast: every one would be new', async ({ page }) => {
  await scanned.find(([, state]) => state === 'a calendar with no current version')![2](page);
  await expect(page.locator('.preview-runs li')).toHaveCount(3);
  await expect(page.locator('.preview-runs :is(li.added, .preview-run-mark)')).toHaveCount(0);
});

test('the calendar list filters by the latest version status on the server', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/calendars?ns=billing');
  await expect(page.getByRole('link', { name: 'support-window', exact: true })).toBeVisible();

  // The amber wash's meaning shows beside the row while keyboard focus is in it, not only on hover.
  const draftLink = page.getByRole('link', { name: 'office-hours', exact: true });
  const hint = page.getByRole('row').filter({ has: draftLink }).locator('.row-hint');
  expect((await hint.boundingBox())?.width ?? 0).toBeLessThan(2);
  await draftLink.focus();
  await expect.poll(async () => (await hint.boundingBox())?.width ?? 0).toBeGreaterThan(100);
  await expect(hint).toHaveText('Draft v3 is newer than current v2 and waits to be published.');

  const filtered = page.waitForRequest((request) => new URL(request.url()).searchParams.get('latestStatus') === 'draft');
  await page.getByRole('button', { name: /^Filters/ }).click();
  await page.getByLabel('Status of latest version').selectOption('draft');
  await filtered;

  await expect(page.getByRole('link', { name: 'support-window', exact: true })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'office-hours', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: /Status: draft/ })).toBeVisible();
  expect(page.url()).toContain('status=draft');
});

test('publishing a draft calendar sends one publish request carrying the candidate and the reason', async ({ page }) => {
  const publishes: unknown[] = [];
  await mockDashboard(page, { controls: true, onPublish: (body) => publishes.push(body) });
  await page.goto('/#/calendars/sys/office-hours?ns=billing&v=3');

  // What the publication retimes and what its forecast changes sit beside the button, before the click.
  const impact = page.getByRole('list', { name: 'What publishing changes' });
  await expect(impact.getByText('Retimes up to 1 bound schedule to this version.')).toBeVisible();
  await expect(impact.getByText('1 added, 0 removed over the next 3 windows.')).toBeVisible();
  // A live schedule binds the calendar, so archiving is refused before it is asked for.
  await page.locator('.detail-actions > summary').click();
  await expect(page.getByRole('button', { name: 'Archive calendar' })).toBeDisabled();
  await expect(page.getByText('1 schedule binds this calendar.', { exact: false })).toBeVisible();

  await page.getByRole('button', { name: 'Publish version 3' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText(/up to 1 bound schedule is retimed/)).toBeVisible();
  await dialog.getByLabel(/Reason \(required/).fill('Saturday mornings open from July.');
  await dialog.getByRole('button', { name: 'Publish', exact: true }).click();

  await expect(page.getByText('Version 3 published; 1 schedule retimed.')).toBeVisible();
  expect(publishes).toEqual([
    { expectedCurrentVersion: 2, candidateVersion: 3, overdueDecision: 'refuse', reasonMessage: 'Saturday mornings open from July.' }
  ]);
});

test('the enqueue picker walks every catalog page and offers a job from page three', async ({ page }) => {
  await mockDashboard(page, { controls: true, catalogPages: true });
  await page.goto('/#/enqueue?ns=billing');

  await page.getByRole('button', { name: 'Job name' }).click();
  await page.getByRole('textbox', { name: 'Job name filter' }).fill('report-204');
  const option = page.getByRole('option', { name: 'report-204' });
  await expect(option).toBeVisible();
  await option.click();
  await expect(page.getByRole('button', { name: 'Job name' })).toContainText('report-204');
});

test('the enqueue form sends lane, concurrency key, and tags as the server would store them', async ({ page }) => {
  let sent: unknown = null;
  await mockDashboard(page, { controls: true, onEnqueue: (body) => { sent = body; } });
  await page.goto('/#/enqueue?ns=billing&jobName=send-invoice');

  await page.getByLabel('Lane').fill(' Reports ');
  await page.getByLabel('Concurrency key').fill('customer:42');
  await page.getByRole('button', { name: 'Add tag' }).click();
  await page.getByLabel('Tag 1 name').fill('Source');
  await page.getByLabel('Tag 1 value').fill('dashboard');
  await page.getByRole('button', { name: 'Add tag' }).click();
  await page.getByLabel('Tag 2 name').fill('review-needed');
  await page.getByRole('button', { name: 'Enqueue job' }).click();

  await expect(page.locator('.control-message')).toContainText('Job enqueued.');
  expect(sent).toMatchObject({
    lane: 'reports',
    concurrencyKey: 'customer:42',
    tags: [
      { name: 'source', value: 'dashboard' },
      { name: 'review-needed', value: null }
    ]
  });
});

test('an ended session shows one notice and sends nothing more until reload', async ({ page }) => {
  let ended = false;
  let sentAfter = 0;
  await mockDashboard(page, {
    controls: true,
    sessionEnded: () => ended,
    onRequest: () => {
      if (ended) sentAfter++;
    }
  });
  await page.goto('/#/jobs');
  await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();

  ended = true;
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  const notice = page.getByRole('alert');
  await expect(notice).toHaveText(/^Session ended·Reload to sign in again\.\s*Reload$/);
  await expect(notice.getByRole('button', { name: 'Reload' })).toBeVisible();
  await expect(page.getByText('Session ended').first()).toBeVisible();
  // Calls already in flight when the first 401 landed may still arrive; none starts after it.
  await page.waitForTimeout(300);
  const first = sentAfter;
  expect(first).toBeGreaterThan(0);

  // Past the query retry delay and after a focus nothing is sent, and the freshness buttons are disabled.
  await page.evaluate(() => window.dispatchEvent(new Event('focus')));
  await page.waitForTimeout(2_500);
  await expect(page.getByRole('button', { name: 'Refresh now' }).first()).toBeDisabled();
  expect(sentAfter).toBe(first);
});

test('a caller holding read and control acts on jobs, but cannot clone or enqueue', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read', 'acta.control'] });
  await page.goto(`/#/jobs/${jobRef}`);

  await expect(page.getByRole('button', { name: 'Run again' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Clone' })).toHaveCount(0);
  await expect(page.locator('.mode-chip')).toHaveCount(0);
});

test('a caller holding read and control requeues quarantined outbox rows, but cannot discard them', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read', 'acta.control'], quarantined: [...quarantinedRows] });
  await page.goto('/');

  await expect(page.getByRole('button', { name: 'Requeue' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Discard' })).toHaveCount(0);
});

test('a new calendar\'s URL opens no editor for a caller without admin', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read', 'acta.control'] });
  await page.goto('/#/calendars/sys/new-hours?role=availability');

  await expect(page.getByRole('heading', { name: 'new-hours' }).first()).toBeVisible();
  await expect(page.getByRole('button', { name: /Save as version/ })).toHaveCount(0);
});

test('a caller holding read and enqueue clones a job, and acts on none', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read', 'acta.enqueue'] });
  await page.goto(`/#/jobs/${jobRef}`);

  await page.locator('.detail-actions > summary').click();
  await expect(page.getByRole('link', { name: 'Clone job', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Run again' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Raise signal' })).toHaveCount(0);
});

test('a reader on a host with controls on sees no control and the read-only chip', async ({ page }) => {
  await mockDashboard(page, { controls: true, permissions: ['acta.read'] });
  await page.goto(`/#/jobs/${jobRef}`);

  await expect(page.locator('.mode-chip')).toBeVisible();
  await expect(page.locator('.detail-actions')).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Run again' })).toHaveCount(0);
});

test('read-only deployment hides controls and rejects a direct request', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${jobRef}`);

  await expect(page.locator('.mode-chip')).toBeVisible();
  await expect(page.locator('.mode-chip')).toHaveText('Read only');
  await expect(page.getByRole('button', { name: 'Run again' })).toHaveCount(0);
  const status = await page.evaluate(async (ref) => {
    const response = await fetch(`api/v1/jobs/${ref}/restart`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Acta-Control': 'true' },
      body: JSON.stringify({ reasonMessage: 'bypass attempt' })
    });
    return response.status;
  }, jobRef);
  expect(status).toBeGreaterThanOrEqual(400);
});

test('Jobs and Job Detail fit a mobile viewport without page overflow', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs?ns=billing');

  await expect(page.getByRole('button', { name: 'Open navigation' })).toBeVisible();
  await expect(page.getByRole('link', { name: /send-invoice/ })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

  await page.getByRole('link', { name: /send-invoice/ }).click();
  await expect(page.getByRole('heading', { name: 'send-invoice', exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test('a definition\'s performance fits a phone without sideways scroll, its values tables open', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/definitions/billing/send-invoice?ns=billing');

  await expect(page.getByRole('img', { name: /^Trend of succeeded/ })).toBeVisible();
  await page.locator('.perf-values > summary').click();
  await expect(page.getByRole('table', { name: 'Succeeded execution durations per interval' })).toBeVisible();
  // At this width main clips what overflows it, so main's own width is the one that shows an overflow.
  expect(await page.locator('main').evaluate((main) => main.scrollWidth <= main.clientWidth)).toBe(true);
});

test("a definition's performance writes its times in the zone the Timestamps setting names", async ({ browser, baseURL }) => {
  // A zone off the hour, where the day's read runs 21:00Z to 21:00Z.
  const context = await browser.newContext({ baseURL, timezoneId: 'Asia/Kabul' });
  const page = await context.newPage();
  await page.clock.install({ time: new Date('2026-07-14T20:40:00Z') });
  await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'crna-prst', timestamps: 'utc' })));
  await mockDashboard(page, { controls: false });
  await page.goto('/#/definitions/billing/send-invoice?ns=billing');

  const trend = page.locator('figure.chart', { has: page.getByRole('heading', { name: 'Over time' }) });
  await expect(trend.locator('.chart-readout b').first()).toHaveText('20:30 to 21:00');
  await expect(trend.locator('.chart-axis.x .tick').first()).toHaveText('21:00');
  await page.locator('.perf-values > summary').click();
  await expect(page.locator('.perf-values > summary')).toContainText('Times in UTC (+00:00)');
  await expect(page.getByRole('table', { name: 'Succeeded execution durations per interval' }).locator('tbody tr td').first()).toHaveText('21:00 to 21:30');
  await context.close();
});

test('a stacked list row gives every cell the whole width of its card on a phone, and a line as tall as its text', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, {
    controls: true,
    alerts: [alertRow],
    schedules: [scheduleRow(30_000)],
    workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')]
  });
  for (const list of ['alerts', 'schedules', 'workers', 'jobs']) {
    await page.goto(`/#/${list}?ns=billing`);
    const row = page.locator('table.data tbody tr').first();
    await expect(row).toBeVisible();
    const card = await row.evaluate((card) => {
      const shown = [...card.children].filter((cell) => getComputedStyle(cell).display !== 'none');
      const labelled = shown.filter((cell) => !cell.classList.contains('col-actions'));
      const valueBox = (cell: Element) => {
        const value = document.createRange();
        value.selectNodeContents(cell);
        return value.getBoundingClientRect();
      };
      return {
        // Each cell's share of its card, in percent.
        narrowest: Math.min(...shown.map((cell) => Math.round((cell.getBoundingClientRect().width / card.clientWidth) * 100))),
        // A cell is as tall as what it holds, however many lines that is: stacked at a table row's height each, the
        // cells of one card would fill the screen.
        loosest: Math.max(...labelled.map((cell) => Math.round(cell.getBoundingClientRect().height - valueBox(cell).height))),
        // Row actions share their line in equal parts, each on one line of text.
        actionWidths: new Set([...card.querySelectorAll('td.col-actions button')].map((button) => Math.round(button.getBoundingClientRect().width))).size,
        // Every value starts where the others do, a number among them.
        valueEdges: new Set(labelled.map((cell) => Math.round(valueBox(cell).left))).size
      };
    });
    expect(card.narrowest, list).toBeGreaterThan(80);
    expect(card.loosest, list).toBeLessThan(10);
    expect(card.valueEdges, list).toBe(1);
    expect(card.actionWidths, list).toBe(list === 'alerts' ? 1 : 0);
  }
});

// A first look across namespaces: the system jobs, a permanent job many firings in, a tenant's job, and a failed one.
const firstLookJobs = [
  { ...job, jobRef: 'job_019f9b3509487d1b911f2020158384b1', jobNamespace: 'quickstart', jobName: 'sys.retention', status: 'idle', executionNumber: 28, failureCount: 0, idempotencyKey: null },
  { ...job, jobRef: 'job_019f9b3509487d1b911f2020158384b2', jobNamespace: 'quickstart', jobName: 'sys.outbox', status: 'executing', executionNumber: 1412, failureCount: 0, idempotencyKey: null },
  { ...job, jobRef: 'job_019f9b3509487d1b911f2020158384b3', jobNamespace: 'quickstart', jobName: 'reports.nightly-revenue-summary', status: 'idle', executionNumber: 28, failureCount: 0, idempotencyKey: null },
  { ...job, jobRef: 'job_019f9b3509487d1b911f2020158384b4', jobNamespace: 'quickstart', jobName: 'send-invoice', tenantName: 'acme-industries', status: 'ready', nextRunAtUtc: '2026-07-14T08:05:00Z', executionNumber: 3, failureCount: 2 },
  { ...job, jobRef: 'job_019f9b3509487d1b911f2020158384b5', jobNamespace: 'quickstart', jobName: 'send-invoice', tenantName: 'globex', executionNumber: 15, failureCount: 15 }
];

test('the Jobs table shows every column at a 1440 px viewport', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockDashboard(page, { controls: true, jobs: firstLookJobs });
  await page.goto('/#/jobs');

  const wrap = page.locator('.table-wrap');
  await expect(wrap.getByRole('link', { name: /reports\.nightly-revenue-summary/ })).toBeVisible();
  expect(await wrap.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
  const wrapBox = (await wrap.boundingBox())!;
  const executionsBox = (await wrap.getByRole('columnheader', { name: 'Executions' }).boundingBox())!;
  expect(executionsBox.x + executionsBox.width).toBeLessThanOrEqual(wrapBox.x + wrapBox.width);
});

// A first look at the catalog: the first-job sample's two jobs, the system jobs, which take no input, and two app jobs
// with longer names and limits.
const firstLookDefinition = (jobName: string, inputTypeName: string, resultTypeName: string | null, limits: object = {}) => ({
  jobNamespace: 'quickstart',
  jobName,
  status: 'active',
  inputTypeName,
  resultTypeName,
  priorityEffective: 'normal',
  priorityOverride: null,
  maxAttemptsEffective: 15,
  maxAttemptsOverride: null,
  concurrencyLimitEffective: null,
  concurrencyLimitOverride: null,
  rateLimitEffective: null,
  rateLimitOverride: null,
  rateName: null,
  modifiedAtUtc: timestamp,
  ...limits
});
const firstLookDefinitions = [
  firstLookDefinition('print-label', 'Shipping.PrintLabel', null, { maxAttemptsEffective: 1 }),
  firstLookDefinition('ship-order', 'Shipping.ShipOrder', 'Shipping.ShipmentLabel'),
  firstLookDefinition('sys.alerts', 'Acta.NoInput', null, { priorityEffective: 'high', concurrencyLimitEffective: 1 }),
  firstLookDefinition('sys.retention', 'Acta.NoInput', null, { concurrencyLimitEffective: 1 }),
  firstLookDefinition('reports.nightly-revenue-summary', 'Quickstart.Reports.RevenueSummaryRequest', 'Quickstart.Reports.RevenueSummary', {
    concurrencyLimitEffective: 1
  }),
  firstLookDefinition('send-invoice', 'Quickstart.Billing.SendInvoice', 'Quickstart.Billing.InvoiceReceipt', {
    maxAttemptsEffective: 5,
    maxAttemptsOverride: 5,
    concurrencyLimitEffective: 4,
    rateLimitEffective: '100/1m',
    rateName: 'stripe'
  })
];

test('the Definitions table shows every column at a 1440 px viewport, and a job with no input reads none', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockDashboard(page, { controls: true, definitions: firstLookDefinitions });
  await page.goto('/#/definitions');

  const wrap = page.locator('.table-wrap');
  await expect(wrap.getByRole('link', { name: 'ship-order', exact: true })).toBeVisible();
  expect(await wrap.evaluate((el) => el.scrollWidth <= el.clientWidth)).toBe(true);
  const wrapBox = (await wrap.boundingBox())!;
  const modifiedBox = (await wrap.getByRole('columnheader', { name: 'Modified' }).boundingBox())!;
  expect(modifiedBox.x + modifiedBox.width).toBeLessThanOrEqual(wrapBox.x + wrapBox.width);
  // A name too long for its share ends in an ellipsis and keeps its link to the definition's jobs.
  const reportsRow = wrap.getByRole('row').filter({ has: page.getByRole('link', { name: 'reports.nightly-revenue-summary', exact: true }) });
  const nameBox = (await reportsRow.locator('td').first().boundingBox())!;
  const drillBox = (await reportsRow.getByRole('link', { name: "View this definition's jobs" }).boundingBox())!;
  expect(drillBox.x + drillBox.width).toBeLessThanOrEqual(nameBox.x + nameBox.width);
  const alertsRow = wrap.getByRole('row').filter({ has: page.getByRole('link', { name: 'sys.alerts', exact: true }) });
  await expect(alertsRow.locator('td[data-label="Input"]')).toHaveText('none');
});

test('appearance defaults, themes, accents, text sizing, persistence, and reset stay coherent', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  // A first visit takes the scheme the OS asks for; pin it dark so the first built-in theme is the one on screen.
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto('/');

  const first = await page.evaluate(() => {
    const root = document.documentElement;
    return {
      theme: root.dataset.theme,
      scheme: root.dataset.scheme,
      font: root.dataset.font,
      textSize: root.dataset.textSize,
      colorScheme: root.style.colorScheme,
      overlayContent: getComputedStyle(document.body, '::before').content,
      bodyBackground: getComputedStyle(document.body).backgroundImage,
    };
  });
  expect(first).toEqual({
    theme: 'crna-prst',
    scheme: 'dark',
    font: 'sans',
    textSize: 'default',
    colorScheme: 'dark',
    // Nothing is drawn behind operational data: no arc, pool or glow.
    overlayContent: 'none',
    bodyBackground: 'none',
  });
  // The theme names these; the stylesheet derives the rest from them.
  expect(await painted(page, ['--bg', '--panel', '--sidebar', '--ink', '--accent', '--accent-solid', '--on-accent'])).toEqual([
    '#0d0e11', '#15161a', '#101114', '#e5e7ec', '#cfd4de', '#cfd4de', '#0d0e11',
  ]);

  const trigger = page.getByRole('button', { name: /^Appearance$/ });
  await trigger.click();
  await expect(page.getByRole('radio', { name: 'Black Peak' })).toBeFocused();
  // The popover is its settings and nothing over them: no heading, and no switch that follows the OS.
  await expect(page.getByRole('switch')).toHaveCount(0);
  await expect(page.locator('.appearance-menu .popover > :first-child')).toHaveText(/^\s*Theme/);

  const popoverGeometry = await page.evaluate(() => {
    const nav = document.querySelector<HTMLElement>('nav.side');
    const sideScroll = document.querySelector<HTMLElement>('.side-scroll');
    const popover = document.querySelector<HTMLElement>('.appearance-menu .popover');
    if (!nav || !sideScroll || !popover) return null;

    const navRect = nav.getBoundingClientRect();
    const popoverRect = popover.getBoundingClientRect();
    const visiblePoint = document.elementFromPoint(popoverRect.right - 2, popoverRect.top + 20);
    return {
      extendsPastSidebar: popoverRect.right > navRect.right,
      rightEdgeVisible: visiblePoint !== null && popover.contains(visiblePoint),
      navigationHasHorizontalOverflow: sideScroll.scrollWidth > sideScroll.clientWidth,
    };
  });
  expect(popoverGeometry).toEqual({
    extendsPastSidebar: true,
    rightEdgeVisible: true,
    navigationHasHorizontalOverflow: false,
  });

  await page.getByRole('radio', { name: 'Triglav Snow' }).check();
  await page.getByRole('radio', { name: 'Violet' }).check();
  await page.getByRole('radio', { name: 'Large' }).check();

  const triglavViolet = await page.evaluate(() => {
    const root = document.documentElement;
    return {
      theme: root.dataset.theme,
      scheme: root.dataset.scheme,
      textSize: root.dataset.textSize,
      colorScheme: root.style.colorScheme,
      rowHeight: getComputedStyle(root).getPropertyValue('--grid-row-height').trim(),
      stored: JSON.parse(localStorage.getItem('acta-appearance-v2') ?? 'null'),
    };
  });
  expect(triglavViolet).toEqual({
    theme: 'triglav',
    scheme: 'light',
    textSize: 'large',
    colorScheme: 'light',
    rowHeight: '50px',
    stored: { themeId: 'triglav', accentByTheme: { triglav: 3 }, customThemes: [], textSize: 'large', tableDensity: 'comfortable', timestamps: 'relative' },
  });
  expect(await painted(page, ['--bg', '--panel', '--accent'])).toEqual(['#ffffff', '#ffffff', '#733e99']);

  // An accent changes no neutral.
  await page.getByRole('radio', { name: 'Copper' }).check();
  expect(await painted(page, ['--bg', '--panel', '--accent'])).toEqual(['#ffffff', '#ffffff', '#90451a']);

  // Each theme keeps the accent chosen for it: Karst Stone opens on its first, and Triglav Snow is still on Copper.
  await page.getByRole('radio', { name: 'Karst Stone' }).check();
  await expect(page.getByRole('radio', { name: 'Umber' })).toBeChecked();
  await page.getByRole('radio', { name: 'Petrol' }).check();
  await page.getByRole('radio', { name: 'Small' }).check();
  const kras = await page.evaluate(() => {
    const root = document.documentElement;
    const heading = document.querySelector<HTMLElement>('.page-head h1')!;
    const probe = document.body.appendChild(document.createElement('i'));
    probe.style.borderRadius = 'var(--radius-panel)';
    const radius = getComputedStyle(probe).borderTopLeftRadius;
    probe.remove();
    return {
      font: root.dataset.font,
      colorScheme: root.style.colorScheme,
      radius,
      rowHeight: getComputedStyle(root).getPropertyValue('--grid-row-height').trim(),
      headingFont: getComputedStyle(heading).fontFamily,
      figures: getComputedStyle(heading).fontVariantNumeric,
      ruledBackground: getComputedStyle(document.body, '::before').backgroundImage,
    };
  });
  // Karst Stone is its data: a warm base, a serif face with lining figures, and a tighter corner.
  expect(kras).toEqual({
    font: 'serif',
    colorScheme: 'light',
    radius: '8px',
    rowHeight: '38px',
    headingFont: expect.stringMatching(/^"?Sitka Text/),
    figures: 'lining-nums tabular-nums',
    ruledBackground: 'none',
  });
  expect(await painted(page, ['--bg', '--panel', '--sidebar', '--accent', '--bad', '--badge-bad-bg'])).toEqual([
    '#f4eee2', '#f8f3e9', '#e7dfd0', '#2b5570', '#751b1c', '#ecd6d2',
  ]);
  await page.getByRole('radio', { name: 'Triglav Snow' }).check();
  await expect(page.getByRole('radio', { name: 'Copper' })).toBeChecked();
  // Triglav Snow names no status colour, so Karst Stone's are taken back and the stylesheet's own show.
  expect(await painted(page, ['--bad'])).toEqual(['#921a1f']);

  await page.getByRole('radio', { name: 'Compact' }).check();
  await expect(page.locator('html')).toHaveAttribute('data-table-density', 'compact');
  expect(await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--grid-row-height').trim())).toBe('32px');

  await page.getByRole('button', { name: 'Restore defaults' }).click();
  await expect(page.getByRole('radio', { name: 'Black Peak' })).toBeChecked();
  await expect(page.getByRole('radio', { name: 'Steel' })).toBeChecked();
  await expect(page.getByRole('radio', { name: 'Default', exact: true })).toBeChecked();
  await expect(page.getByRole('radio', { name: 'Comfortable' })).toBeChecked();
  await expect(page.getByRole('radio', { name: 'Relative' })).toBeChecked();

  await page.keyboard.press('Escape');
  await expect(page.getByRole('button', { name: /^Appearance$/ })).toBeFocused();
});

test('a first visit takes the scheme the OS asks for, once, and the theme then stays whatever the OS does', async ({ page }) => {
  await page.emulateMedia({ colorScheme: 'light' });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  const root = page.locator('html');
  await expect(root).toHaveAttribute('data-theme', 'triglav');
  expect(await page.evaluate(() => JSON.parse(localStorage.getItem('acta-appearance-v2')!).themeId)).toBe('triglav');
  await page.emulateMedia({ colorScheme: 'dark' });
  await expect(root).toHaveAttribute('data-theme', 'triglav');
  await page.reload();
  await expect(root).toHaveAttribute('data-theme', 'triglav');

  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await expect(page.getByRole('radio', { name: 'Triglav Snow' })).toBeFocused();
  // The arrow keys choose as a click does, from the light themes into the dark ones.
  await page.keyboard.press('ArrowUp');
  await expect(root).toHaveAttribute('data-theme', 'korita');
  await expect(page.getByRole('radio', { name: 'Wild Lake' })).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  await expect(root).toHaveAttribute('data-theme', 'kras');

  // Restoring the defaults asks the OS again.
  await page.getByRole('button', { name: 'Restore defaults' }).click();
  await expect(root).toHaveAttribute('data-theme', 'crna-prst');
});

test('stored appearance that cannot be read shows the first built-in theme, and nothing breaks', async ({ page }) => {
  const thrown: string[] = [];
  page.on('pageerror', (error) => thrown.push(error.message));
  // The OS asks for light, which only a first visit follows.
  await page.emulateMedia({ colorScheme: 'light' });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  for (const stored of [
    '{',
    '"kras"',
    '[]',
    JSON.stringify({ themeId: 42, accentByTheme: [], customThemes: 'none', textSize: null }),
    JSON.stringify({
      themeId: 'custom-9',
      accentByTheme: { 'crna-prst': 99, 'custom-9': 1 },
      customThemes: [null, 7, { id: 'custom-9', name: 'Broken', base: 'url(x)', accents: [] }, { id: 'custom-8', name: 'No accent', base: '#101010' }],
    }),
  ]) {
    await page.evaluate((value) => localStorage.setItem('acta-appearance-v2', value), stored);
    await page.reload();
    await expect(page.locator('html'), stored).toHaveAttribute('data-theme', 'crna-prst');
    await expect(page.getByRole('heading', { level: 1, name: 'Jobs' }), stored).toBeVisible();
    expect(await painted(page, ['--bg', '--accent']), stored).toEqual(['#0d0e11', '#cfd4de']);
    await page.getByRole('button', { name: 'Appearance', exact: true }).click();
    await expect(page.getByRole('radio', { name: 'Black Peak' }), stored).toBeChecked();
    await expect(page.getByRole('radio', { name: 'Steel' }), stored).toBeChecked();
    // What could not be read is not listed.
    await expect(page.getByRole('radiogroup', { name: 'Theme' }).getByRole('radio'), stored).toHaveCount(THEMES.length);
  }
  expect(thrown).toEqual([]);
});

test('a custom theme is written as JSON in the list\'s place, shown, kept, edited under its id, and removed', async ({ page }) => {
  await page.emulateMedia({ colorScheme: 'dark' });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  const popover = page.locator('.appearance-menu .popover');
  const frame = () => popover.evaluate((popover) => { const box = popover.getBoundingClientRect(); return [box.top, box.height]; });
  const listed = await frame();

  await page.getByRole('button', { name: 'New theme' }).click();
  const editor = page.getByRole('textbox', { name: 'New theme' });
  await expect(editor).toBeFocused();
  // The editor takes the list's room, so nothing in the popover moves.
  expect(await frame()).toEqual(listed);
  // The draft is selected whole: what is typed or pasted next replaces it.
  expect(JSON.parse(await editor.inputValue())).toMatchObject({ name: 'Black Peak 2', base: '#0d0e11' });
  const nordJson = '{ "name": "Nord", "base": "#1c212b", "accents": ["#88c0d0", { "name": "Aurora", "color": "#bf616a" }], "radius": 3 }';
  await page.keyboard.insertText(nordJson);
  await expect(editor).toHaveValue(nordJson);

  // What cannot be read stays in the editor with its reason, and Escape closes the editor alone.
  await editor.fill('{ "name": "Nord", "base": "navy", "accent": "#88c0d0" }');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('alert')).toHaveText('"base" must be a hex color such as #1c212b.');
  expect(await frame()).toEqual(listed);
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog', { name: 'Appearance' })).toBeVisible();
  await expect(page.getByRole('radio', { name: 'Black Peak' })).toBeFocused();

  // A file is read into the editor.
  await page.getByRole('button', { name: 'New theme' }).click();
  await page.locator('.appearance-menu input[type="file"]').setInputFiles({
    name: 'nord.json',
    mimeType: 'application/json',
    buffer: Buffer.from(nordJson),
  });
  await expect(editor).toHaveValue(/"Aurora"/);
  await page.getByRole('button', { name: 'Save' }).click();

  const nord = page.getByRole('radio', { name: 'Nord' });
  await expect(nord).toBeChecked();
  await expect(nord).toBeFocused();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'custom-1');
  await expect(page.locator('html')).toHaveAttribute('data-scheme', 'dark');
  // The theme names a base, two accents and a radius. The stylesheet makes the rest, a readable ink among it.
  expect(await painted(page, ['--bg', '--accent'])).toEqual(['#1c212b', '#88c0d0']);
  expect(await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--radius-panel'))).toContain('3px');
  await page.getByRole('radio', { name: 'Aurora' }).check();
  expect(await painted(page, ['--accent'])).toEqual(['#bf616a']);

  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'custom-1');
  expect(await painted(page, ['--bg', '--accent'])).toEqual(['#1c212b', '#bf616a']);

  // Edited, it keeps its id and its place under a new name, and the accent chosen for it.
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('button', { name: 'Edit Nord' }).click();
  const edited = page.getByRole('textbox', { name: 'Edit theme' });
  await edited.fill((await edited.inputValue()).replace('"Nord"', '"Nordic"').replace('#1c212b', '#20242e'));
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('radio', { name: 'Nordic' })).toBeChecked();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'custom-1');
  expect(await painted(page, ['--bg', '--accent'])).toEqual(['#20242e', '#bf616a']);

  // Removed while on screen, it leaves the first built-in theme, and nothing of it in storage.
  await page.getByRole('button', { name: 'Remove Nordic' }).click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'crna-prst');
  await expect(page.getByRole('radio', { name: 'Black Peak' })).toBeFocused();
  await expect(page.getByRole('radiogroup', { name: 'Theme' }).getByRole('radio')).toHaveCount(THEMES.length);
  expect(await page.evaluate(() => JSON.parse(localStorage.getItem('acta-appearance-v2')!))).toMatchObject({ themeId: 'crna-prst', customThemes: [], accentByTheme: {} });
});

test('the theme on screen is in view when the popover opens and after a save, however long the list', async ({ page }) => {
  const customThemes = Array.from({ length: 8 }, (_, index) => ({ id: `custom-${index + 1}`, name: `Light ${index + 1}`, base: '#f6f4ef', accents: ['#0b5a8f'] }));
  await page.addInitScript((stored) => localStorage.setItem('acta-appearance-v2', JSON.stringify(stored)), { themeId: 'custom-8', customThemes });
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  const inView = (name: string) => page.getByRole('radio', { name, exact: true }).evaluate((radio) => {
    const row = radio.closest('.theme-row')!.getBoundingClientRect();
    const list = radio.closest('.theme-list')!.getBoundingClientRect();
    return row.top >= list.top && row.bottom <= list.bottom;
  });

  // The last of the light themes is under the list's fold.
  await expect(page.getByRole('radio', { name: 'Light 8', exact: true })).toBeFocused();
  expect(await inView('Light 8')).toBe(true);
  expect(await inView('Black Peak')).toBe(false);

  await page.getByRole('button', { name: 'New theme' }).click();
  await page.getByRole('textbox', { name: 'New theme' }).fill('{ "name": "Zarja", "base": "#f6f4ef", "accent": "#0b5a8f" }');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('radio', { name: 'Zarja', exact: true })).toBeFocused();
  expect(await inView('Zarja')).toBe(true);
});

test('open tabs follow each other, so a theme saved in one is not lost to a setting changed in another', async ({ page, context }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  const other = await context.newPage();
  await mockDashboard(other, { controls: false });
  await other.goto('/#/jobs');

  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('button', { name: 'New theme' }).click();
  await page.getByRole('textbox', { name: 'New theme' }).fill('{ "name": "Nord", "base": "#1c212b", "accent": "#88c0d0" }');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'custom-1');

  // The other tab shows the theme without a reload, and a setting changed there keeps it.
  await expect(other.locator('html')).toHaveAttribute('data-theme', 'custom-1');
  expect(await painted(other, ['--bg', '--accent'])).toEqual(['#1c212b', '#88c0d0']);
  await other.getByRole('button', { name: 'Appearance', exact: true }).click();
  await other.getByRole('radiogroup', { name: 'Text size' }).getByRole('radio', { name: 'Large' }).check();
  await expect(page.locator('html')).toHaveAttribute('data-text-size', 'large');
  await expect(page.getByRole('radio', { name: 'Nord' })).toBeChecked();
  expect(await page.evaluate(() => JSON.parse(localStorage.getItem('acta-appearance-v2')!))).toMatchObject({ themeId: 'custom-1', textSize: 'large', customThemes: [{ name: 'Nord' }] });
});

// An older browser draws what tokens.css declares outside its feature query, so the test takes the query out and reads again.
for (const [browser, derives] of [['', true], [', in a browser that cannot read one colour from another', false]] as const) {
  test(`every built-in theme keeps its text readable with every one of its accents, on each surface that carries it${browser}`, async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  if (!derives) {
    const removed = await page.evaluate(() => {
      let removed = 0;
      for (const sheet of document.styleSheets) {
        for (let index = sheet.cssRules.length - 1; index >= 0; index--) {
          const rule = sheet.cssRules[index];
          if (rule instanceof CSSSupportsRule && rule.conditionText.includes('oklab(from')) {
            sheet.deleteRule(index);
            removed++;
          }
        }
      }
      return removed;
    });
    expect(removed).toBe(1);
  }
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  const themes = page.getByRole('radiogroup', { name: 'Theme' }).getByRole('radio');
  const accents = page.getByRole('radiogroup', { name: 'Accent' }).getByRole('radio');
  const low: string[] = [];
  const read: string[] = [];
  for (let theme = 0; theme < await themes.count(); theme++) {
    await themes.nth(theme).check();
    await expect(accents).toHaveCount(BUILTIN_THEMES[theme].accents.length);
    for (let accent = 0; accent < await accents.count(); accent++) {
      await accents.nth(accent).check();
      // The accent chosen is the accent drawn, or every reading below is of the first one.
      expect(await painted(page, ['--accent'])).toEqual([BUILTIN_THEMES[theme].accents[accent].color]);
      low.push(...await page.evaluate(() => {
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = 1;
        const context = canvas.getContext('2d', { willReadFrequently: true })!;
        const probe = document.body.appendChild(document.createElement('i'));
        // Paints the layers bottom up and reads the pixel, so a wash is read over the surface under it.
        const pixel = (layers: string[]) => {
          context.clearRect(0, 0, 1, 1);
          for (const token of layers) {
            probe.style.color = `var(--${token})`;
            context.fillStyle = getComputedStyle(probe).color;
            context.fillRect(0, 0, 1, 1);
          }
          return [...context.getImageData(0, 0, 1, 1).data].slice(0, 3);
        };
        const luminance = (rgb: number[]) => {
          const [red, green, blue] = rgb.map((channel) => (channel / 255 <= 0.04045 ? channel / 255 / 12.92 : ((channel / 255 + 0.055) / 1.055) ** 2.4));
          return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
        };
        const low: string[] = [];
        const reads = (text: string, floor: number, grounds: string[][]) => {
          for (const ground of grounds) {
            const [darker, lighter] = [luminance(pixel([text])), luminance(pixel(ground))].sort((a, b) => a - b);
            const ratio = (lighter + 0.05) / (darker + 0.05);
            if (ratio < floor) low.push(`${text} on ${ground.join(' over ')} ${ratio.toFixed(2)}`);
          }
        };
        const surfaces = [['bg'], ['panel'], ['panel-subtle'], ['panel-elevated'], ['recessed']];
        reads('ink', 7, [['bg'], ['panel'], ['panel-subtle'], ['sidebar']]);
        reads('ink', 4.5, [['panel-hover'], ['panel-elevated'], ['recessed'], ['panel', 'badge-ok-bg'], ['panel', 'badge-warn-bg'], ['panel', 'badge-bad-bg'], ['panel', 'accent-soft'], ['sidebar', 'nav-active-bg'], ['sidebar', 'panel-hover']]);
        // A verdict stands on the canvas, on a wash of its tone, with its reason in muted text. Nothing muted stands on the
        // accent's wash: what it is under takes the ink.
        reads('muted', 4.5, [...surfaces, ['panel-hover'], ['sidebar'], ['panel', 'badge-bg'], ['bg', 'badge-ok-bg'], ['bg', 'badge-warn-bg'], ['badge-bad-bg']]);
        reads('accent', 4.5, [...surfaces, ['sidebar'], ['panel', 'accent-soft']]);
        reads('on-accent', 4.5, [['accent-solid']]);
        // Three statuses are set as text. A running and a held one are a dot, a wire or a mark, which need less.
        for (const [status, floor] of [['ok', 4.5], ['warn', 4.5], ['bad', 4.5], ['run', 3], ['held', 3]] as const) {
          reads(status, floor, [...surfaces, ['panel', `badge-${status}-bg`], ['bg', `badge-${status}-bg`]]);
        }
        // The calendar version on show is washed in the accent, and names its status in the status's tone.
        reads('ok', 4.5, [['panel', 'accent-soft']]);
        reads('warn', 4.5, [['panel', 'accent-soft']]);
        probe.remove();
        const accent = document.querySelector('.appearance-menu .accent.selected')!.getAttribute('title');
        return low.map((pair) => `${document.documentElement.dataset.theme} with ${accent}: ${pair}`);
      }));
    }
    read.push(await page.locator('html').getAttribute('data-theme') ?? '');
  }
  expect(low).toEqual([]);
  expect(read).toEqual(THEMES);
  });
}

test('a choice a list is never without is not a filter: it is not counted, and Clear all leaves it as chosen', async ({ page }) => {
  await mockDashboard(page, { controls: true, alerts: [alertRow], schedules: [scheduleRow(30_000)], namespaces: ['billing', 'shipping'] });
  for (const [address, view, kept] of [['/#/alerts?state=resolved&ns=billing', 'Resolved', 'state=resolved'], ['/#/schedules?live=0&ns=billing', 'All', 'live=0']]) {
    await page.goto(address);
    await expect(page.getByRole('radio', { name: view, exact: true })).toBeChecked();
    // The scope is the one filter in force.
    await page.getByRole('button', { name: 'Filters (1)' }).click();
    await page.getByRole('button', { name: 'Clear all' }).click();
    await expect(page.getByRole('button', { name: 'Filters', exact: true })).toBeVisible();
    await expect(page.getByRole('radio', { name: view, exact: true })).toBeChecked();
    expect(page.url(), address).toContain(kept);
    expect(page.url(), address).not.toContain('ns=');
  }
});

test('a timed pause is stated once on the schedule page, in its status panel, and the controls that open more say so', async ({ page }) => {
  const until = new Date(Date.now() + 190 * 60_000).toISOString();
  let schedule: object = { ...scheduleRow(30_000), status: 'paused', pausedUntilUtc: until };
  await mockDashboard(page, { controls: true });
  await page.route('**/api/v1/schedules/billing/send-invoice/nightly', (route) => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({ origin: 'declared', tenantName: null, inputFormat: null, inputText: null, ...schedule })
  }));
  await page.goto('/#/schedules/billing/send-invoice/nightly?ns=billing');
  await expect(page.getByRole('region', { name: 'Schedule status' }).getByRole('heading')).toHaveText('Schedule paused');
  await expect(page.getByRole('button', { name: 'in 3h. Show exact date and time.' })).toHaveCount(1);
  await expect(page.getByRole('region', { name: 'Schedule identity' })).not.toContainText('resumes');

  schedule = scheduleRow(30_000);
  await page.reload();
  await page.getByLabel('Actions').click();
  const pauseUntil = page.getByRole('button', { name: 'Pause until...' });
  await expect(pauseUntil).toHaveAttribute('aria-expanded', 'false');
  await pauseUntil.click();
  await expect(pauseUntil).toHaveAttribute('aria-expanded', 'true');
  await expect(page.getByRole('button', { name: 'Preview next 10 runs' })).toHaveAttribute('aria-expanded', 'false');
  await page.getByRole('button', { name: 'Preview next 10 runs' }).click();
  await expect(page.getByRole('button', { name: 'Hide next 10 runs' })).toHaveAttribute('aria-expanded', 'true');
});

test('the Schedules panel of a job stands a paused schedule\'s badge and its release together', async ({ page }) => {
  const paused = { ...scheduleRow(30_000), status: 'paused', pausedUntilUtc: new Date(Date.now() + 190 * 60_000).toISOString() };
  await mockDashboard(page, { controls: true });
  await routeJobDetail(page, job, { schedules: [paused], schedulesTotal: 1 });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-schedules');
  const head = panel.locator('.schedule-head').first();
  if (!(await head.isVisible())) await panel.locator('summary').first().click();
  await expect(head).toBeVisible();
  // The name stands at one end of the row and the two at the other, as one element: a row that spreads its
  // elements apart would otherwise leave the badge alone in the middle.
  const state = await head.evaluate((head) => {
    const badge = head.querySelector('.badge')!;
    const release = head.querySelector('.release')!;
    return {
      together: badge.parentElement === release.parentElement && badge.parentElement !== head,
      apart: Math.round(release.getBoundingClientRect().left - badge.getBoundingClientRect().right),
      says: `${badge.textContent} ${release.querySelector('.dim')!.textContent} ${release.querySelector('button')!.firstChild!.textContent!.trim()}`
    };
  });
  expect(state.together).toBe(true);
  expect(state.apart).toBeLessThan(12);
  expect(state.says).toBe('paused resumes in 3h');
});

test('a paused schedule states its release once, among the times, and its status is the badge alone', async ({ page }) => {
  const timed = { ...scheduleRow(30_000), scheduleName: 'timed-pause', status: 'paused', pausedUntilUtc: new Date(Date.now() + 190 * 60_000).toISOString() };
  const open = { ...scheduleRow(30_000), scheduleName: 'open-pause', status: 'paused', pausedUntilUtc: null };
  await mockDashboard(page, { controls: true, schedules: [timed, open] });
  await page.goto('/#/schedules?ns=billing');
  const row = (name: string) => page.locator('table.data tbody tr', { hasText: name });
  // What a cell says on its line: a time's card is not on it.
  const says = (name: string, column: string) => row(name).locator(`td[data-label="${column}"]`).evaluate((cell) => {
    const line = cell.cloneNode(true) as HTMLElement;
    line.querySelectorAll('[popover]').forEach((card) => card.remove());
    return line.textContent!.replace(/\s+/g, ' ').trim();
  });

  await expect(row('timed-pause')).toBeVisible();
  expect([await says('timed-pause', 'Status'), await says('timed-pause', 'Next occurrence')]).toEqual(['paused', 'resumes in 3h']);
  expect([await says('open-pause', 'Status'), await says('open-pause', 'Next occurrence')]).toEqual(['paused', 'until resumed']);
  // The release is a time like any other in its column: it opens its card.
  await expect(row('timed-pause').getByRole('button', { name: 'in 3h. Show exact date and time.' })).toBeVisible();
});

test('a list row stands at the height its text size and density name, whatever it holds', async ({ page }) => {
  test.slow();
  // Each carries a second fact, which joins the first on its line.
  const paused = { ...scheduleRow(30_000), scheduleName: 'paused', status: 'paused', pausedUntilUtc: new Date(Date.now() + 3 * 3_600_000).toISOString() };
  const held = { ...scheduleRow(30_000), scheduleName: 'held', status: 'paused' };
  const gated = { ...scheduleRow(30_000), scheduleName: 'gated', availabilityCalendarName: 'trading-days' };
  await mockDashboard(page, {
    controls: true,
    alerts: [alertRow],
    schedules: [scheduleRow(30_000), paused, held, gated],
    definitions: firstLookDefinitions,
    workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')],
    tenants: tenantRows,
    namespaces: ['billing', 'shipping', 'sys']
  });
  await page.goto('/#/jobs?ns=billing');
  // Between them: text links, references with their copy glyph, status marks, chevron links and buttons.
  const lists = [
    ['Jobs', '/#/jobs?ns=billing'],
    ['Schedules', '/#/schedules?ns=billing'],
    ['Alerts', '/#/alerts?ns=billing'],
    ['Definitions', '/#/definitions'],
    ['Workers', '/#/workers?ns=billing'],
    ['Tenants', '/#/tenants'],
    ['Namespaces', '/#/namespaces'],
    ['Events', '/#/events?ns=billing']
  ];
  const off: string[] = [];
  // Karst Stone sets a serif face, whose line is its own.
  for (const theme of ['crna-prst', 'kras']) {
    for (const textSize of ['small', 'default', 'large']) {
      for (const tableDensity of ['comfortable', 'compact']) {
        await page.evaluate(
          (stored) => localStorage.setItem('acta-appearance-v2', JSON.stringify(stored)),
          { themeId: theme, textSize, tableDensity }
        );
        await page.reload();
        for (const [heading, list] of lists) {
          await page.goto(list);
          await expect(page.getByRole('heading', { level: 1, name: heading })).toBeVisible();
          await expect(page.locator('table.data tbody tr').first()).toBeVisible();
          const row = await page.evaluate(() => {
            const heights = [...document.querySelectorAll('table.data tbody tr')].map((tr) => tr.getBoundingClientRect().height);
            return {
              named: parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--grid-row-height')),
              tallest: Math.max(...heights),
              lowest: Math.min(...heights)
            };
          });
          const asked = { small: 38, default: 44, large: 50 }[textSize]! - (tableDensity === 'compact' ? 6 : 0);
          if (row.named !== asked || Math.abs(row.tallest - row.named) > 0.05 || Math.abs(row.lowest - row.named) > 0.05) {
            off.push(`${theme} ${textSize} ${tableDensity} ${heading}: ${row.lowest} to ${row.tallest}, named ${row.named}`);
          }
        }
      }
    }
  }
  expect(off).toEqual([]);
  await page.goto('/#/schedules?ns=billing');
  await expect(page.locator('table.data tbody tr', { hasText: 'gated' })).toContainText('0 2 * * * in trading-days');
});

// The sides of a focused control's ring that an ancestor clips away: none when the ring shows whole.
const ringCut = (control: Locator) =>
  control.evaluate((node) => {
    const style = getComputedStyle(node);
    const reach = parseFloat(style.outlineWidth) + parseFloat(style.outlineOffset);
    const box = node.getBoundingClientRect();
    const cut: string[] = [];
    for (let parent = node.parentElement; parent; parent = parent.parentElement) {
      const clip = getComputedStyle(parent);
      const edge = parent.getBoundingClientRect();
      const top = edge.top + parent.clientTop;
      const left = edge.left + parent.clientLeft;
      const name = `${parent.tagName.toLowerCase()}.${parent.className}`;
      if (clip.overflowY !== 'visible' && (box.top - reach < top - 0.5 || box.bottom + reach > top + parent.clientHeight + 0.5)) cut.push(`${name} cuts it above or below`);
      if (clip.overflowX !== 'visible' && (box.left - reach < left - 0.5 || box.right + reach > left + parent.clientWidth + 0.5)) cut.push(`${name} cuts it at a side`);
    }
    return cut;
  });

test('a focus ring in the lowest row shows whole, and a ring beside a name stays off it', async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'crna-prst', textSize: 'small', tableDensity: 'compact' })));
  await mockDashboard(page, { controls: true, definitions: firstLookDefinitions });
  await page.goto('/#/events?ns=billing');
  const details = page.locator('table.data').getByRole('button', { name: /^Show full details/ }).first();
  await details.focus();
  expect(await details.evaluate((node) => getComputedStyle(node).outlineStyle)).toBe('solid');
  expect(await ringCut(details)).toEqual([]);

  for (const width of [1280, 390]) {
    await page.setViewportSize({ width, height: 844 });
    await page.goto('/#/definitions');
    const drill = page.locator('.jobs-drill').first();
    await drill.focus();
    expect(await drill.evaluate((node) => getComputedStyle(node).outlineStyle)).toBe('solid');
    expect(await ringCut(drill), `at ${width}px`).toEqual([]);
    const pastTheName = await drill.evaluate((node) => {
      const style = getComputedStyle(node);
      const ringLeft = node.getBoundingClientRect().left - parseFloat(style.outlineWidth) - parseFloat(style.outlineOffset);
      return ringLeft - node.parentElement!.querySelector('.def-name')!.getBoundingClientRect().right;
    });
    expect(pastTheName, `at ${width}px`).toBeGreaterThanOrEqual(0);
  }
});

test('a one-letter definition name is a target clear of the chevron beside it', async ({ page }) => {
  await mockDashboard(page, { controls: true, definitions: [firstLookDefinition('a', 'Shipping.A', null)] });
  await page.goto('/#/definitions');
  await expect(page.locator('.jobs-drill')).toBeVisible();
  expect(await violations(page)).toEqual([]);
});

test('a feed drawn in part keeps each row in place when the row height changes under it', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const feedEvents = Array.from({ length: 150 }, (_, index) => ({ ...event, eventId: String(1000 + index), message: `event ${index}.` }));
  await mockDashboard(page, { controls: false, feedEvents });
  await page.goto('/#/events?ns=billing');
  const wrap = page.locator('.table-wrap');
  await expect(wrap.locator('tbody tr[aria-hidden="true"]')).not.toHaveCount(0);
  await wrap.evaluate((element) => { element.scrollTop = element.scrollHeight / 2; });
  // The rows left undrawn above and below stand as two spacers: with the drawn ones they are the whole feed, and the
  // spacer above is as tall as the rows that come before the first one drawn.
  const feed = () => wrap.evaluate((element) => {
    const named = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--grid-row-height'));
    const spacers = [...element.querySelectorAll('tbody tr[aria-hidden="true"] > td')].map((spacer) => spacer.getBoundingClientRect().height / named);
    const drawn = [...element.querySelectorAll('tbody tr:not([aria-hidden])')];
    const first = Number(/event (\d+)\./.exec(drawn[0].textContent!)![1]);
    return { named, spacers: spacers.length, rows: spacers[0] + drawn.length + spacers[1], firstRowAdrift: first - spacers[0] };
  });
  await expect.poll(feed).toEqual({ named: 44, spacers: 2, rows: 150, firstRowAdrift: 0 });

  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('radio', { name: 'Compact' }).check();
  await expect.poll(feed).toEqual({ named: 38, spacers: 2, rows: 150, firstRowAdrift: 0 });
  await page.getByRole('radio', { name: 'Small' }).check();
  await expect.poll(feed).toEqual({ named: 32, spacers: 2, rows: 150, firstRowAdrift: 0 });
});

test('the events From and To fields take a time in the zone the page writes its times in, and the address keeps UTC', async ({ browser, baseURL }) => {
  // A zone off the hour: four and a half hours ahead of UTC.
  const context = await browser.newContext({ baseURL, timezoneId: 'Asia/Kabul' });
  const page = await context.newPage();
  await mockDashboard(page, { controls: false });
  const read = (instant: string) => page.waitForRequest((request) => {
    const url = new URL(request.url());
    return url.pathname.endsWith('/api/v1/events') && url.searchParams.get('createdFromUtc') === instant;
  });

  // Each time has seconds: a field drops them from its value when they are zero.
  // The address carries UTC; the field shows that instant in the browser's zone, which the note line names with the
  // drawer shut and open.
  const first = read('2026-07-14T10:00:07.000Z');
  await page.goto('/#/events?from=2026-07-14T10:00:07');
  await first;
  const note = page.locator('.toolbar-note');
  await expect(note).toContainText('Times in Asia/Kabul (+04:30)');
  await page.getByRole('button', { name: 'Filters (1)' }).click();
  const from = page.getByLabel('From', { exact: true });
  await expect(from).toHaveValue('2026-07-14T14:30:07');
  await expect(from).toHaveAccessibleDescription('Times in Asia/Kabul (+04:30)');
  await expect(page.getByTitle('Remove the From filter')).toContainText('2026-07-14 14:30:07');
  await expect(note).toContainText('Times in Asia/Kabul (+04:30)');

  // A time typed there is that zone's, and reaches the address and the read as UTC.
  const typed = read('2026-07-14T10:30:09.000Z');
  await from.fill('2026-07-14T15:00:09');
  await from.blur();
  await typed;
  expect(page.url()).toContain('from=2026-07-14T10%3A30%3A09');

  // Under UTC the same field shows and takes UTC.
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('radio', { name: 'UTC' }).check();
  await page.keyboard.press('Escape');
  await expect(from).toHaveValue('2026-07-14T10:30:09');
  await expect(note).toContainText('Times in UTC');
  await expect(page.getByLabel('To', { exact: true })).toBeVisible();
  await context.close();
});

test('on a phone each events date field takes the row under its label', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, timezoneId: 'America/Argentina/Buenos_Aires', viewport: { width: 320, height: 700 } });
  const page = await context.newPage();
  await mockDashboard(page, { controls: false });
  await page.goto('/#/events?from=2026-07-14T10:00:07');
  await page.getByRole('button', { name: 'Filters (1)' }).click();
  await expect(page.getByLabel('From', { exact: true })).toHaveValue('2026-07-14T07:00:07');
  const fields = await page.locator('.toolbar-drawer').evaluate((drawer) => ({
    pageWider: document.documentElement.scrollWidth - document.documentElement.clientWidth,
    rows: Array.from(drawer.querySelectorAll<HTMLElement>('label:has(input[type="datetime-local"])')).map((label) => {
      const box = label.getBoundingClientRect();
      const field = label.querySelector('input')!.getBoundingClientRect();
      const words = document.createRange();
      words.selectNodeContents(label.firstChild!);
      return {
        under: field.top >= words.getBoundingClientRect().bottom - 0.5,
        wholeRow: Math.round(field.width) === Math.round(box.width) && Math.round(box.width) === Math.round(drawer.clientWidth - 2 * parseFloat(getComputedStyle(drawer).paddingLeft))
      };
    })
  }));
  expect(fields).toEqual({ pageWider: 0, rows: [{ under: true, wholeRow: true }, { under: true, wholeRow: true }] });
  await context.close();
});

test('the Timestamps setting changes how every time on the page reads, at once: Z in UTC, no offset in the browser zone', async ({ browser, baseURL }) => {
  // A zone off the hour, and an instant that falls on the next day there.
  const context = await browser.newContext({ baseURL, timezoneId: 'Asia/Kabul' });
  const page = await context.newPage();
  const created = { ...job, createdAtUtc: '2026-07-14T20:26:52Z' };
  await page.clock.install({ time: new Date('2026-07-14T20:30:00Z') });
  await mockDashboard(page, { controls: false, jobs: [created], alerts: [{ ...alertRow, createdAtUtc: created.createdAtUtc }] });
  await page.goto('/#/jobs?ns=billing');

  const row = page.locator('table.data tbody tr').first();
  const time = (shown: string) => row.getByRole('button', { name: `${shown}. Show exact date and time.` });
  await expect(time('3m ago')).toHaveText('3m ago');

  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('radio', { name: 'UTC' }).check();
  await expect(time('2026-07-14 20:26:52Z')).toHaveText('2026-07-14 20:26:52Z');
  await page.getByRole('radio', { name: 'Local' }).check();
  await expect(time('2026-07-15 00:56:52')).toHaveText('2026-07-15 00:56:52');
  await expect(page.locator('html')).toHaveAttribute('data-timestamps', 'local');
  expect(await page.evaluate(() => JSON.parse(localStorage.getItem('acta-appearance-v2')!).timestamps)).toBe('local');

  // The card names the zone the cell leaves out, states the instant in UTC, and adds how far away it is.
  await page.keyboard.press('Escape');
  await time('2026-07-15 00:56:52').click();
  const card = page.locator('.technical-popover:popover-open');
  await expect(card).toContainText('2026-07-15 00:56:52 +04:30 [Asia/Kabul]');
  await expect(card).toContainText('UTC 2026-07-14T20:26:52Z');
  await expect(card).toContainText('3m ago');
  await page.keyboard.press('Escape');

  // The choice is kept, and a detail page reads it as a list does.
  await page.goto(`/#/alerts/${alertRow.alertRef}?ns=billing`);
  await page.reload();
  await expect(page.getByRole('region', { name: 'What happened' })).toBeVisible();
  const raised = page.locator('main').getByRole('button', { name: /\. Show exact date and time\.$/ }).first();
  await expect(raised).toHaveText('2026-07-15 00:56:52');
  await page.getByRole('button', { name: 'Appearance', exact: true }).click();
  await page.getByRole('radio', { name: 'Relative' }).check();
  await expect(raised).toHaveText('3m ago');

  // A page that states its zone states the one its rows are written in.
  await page.getByRole('radio', { name: 'UTC' }).check();
  await page.keyboard.press('Escape');
  await page.goto('/#/events?ns=billing');
  await expect(page.getByText('Times in UTC (+00:00)')).toBeVisible();
  await expect(page.locator('table.data tbody tr').first().getByRole('button', { name: '2026-07-14 08:00:00Z. Show exact date and time.' })).toBeVisible();
  await context.close();
});

test('an instant written out stays inside its card on the narrowest phone at Large text', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, timezoneId: 'Asia/Kabul', viewport: { width: 320, height: 700 } });
  const page = await context.newPage();
  await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'crna-prst', textSize: 'large', timestamps: 'local' })));
  await mockDashboard(page, {
    controls: false,
    schedules: [scheduleRow(30_000)],
    workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')]
  });
  for (const list of ['jobs', 'schedules', 'workers']) {
    await page.goto(`/#/${list}?ns=billing`);
    const times = page.locator('table.data tbody .relative-time > button');
    await expect(times.first()).toHaveText(/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$/);
    const past = await times.evaluateAll((buttons) =>
      buttons.map((button) => Math.round(button.getBoundingClientRect().right - button.closest('td')!.getBoundingClientRect().right)).filter((by) => by > 0)
    );
    expect(past, list).toEqual([]);
  }
  await context.close();
});

test('the Overview\'s time column holds a time written out, in every theme and at every text size, and keeps its share otherwise', async ({ browser, baseURL }) => {
  const context = await browser.newContext({ baseURL, timezoneId: 'Asia/Kabul', viewport: { width: 1280, height: 900 } });
  const page = await context.newPage();
  await mockDashboard(page, {
    controls: false,
    alerts: [alertRow],
    schedules: [scheduleRow(30_000)],
    workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')]
  });
  await page.goto('/');
  const store = (stored: object) => page.evaluate((value) => localStorage.setItem('acta-appearance-v2', JSON.stringify(value)), stored);
  const grid = page.locator('table.data.ledger');
  const times = grid.locator('tbody td:nth-child(4) .relative-time > button');
  // How far each time runs past the room its cell gives it, and how many of the shared tables are wider than their panel.
  const cut = () => times.evaluateAll((buttons) =>
    buttons.map((button) => {
      const cell = button.closest('td')!;
      return Math.ceil(button.getBoundingClientRect().right - (cell.getBoundingClientRect().right - parseFloat(getComputedStyle(cell).paddingRight)));
    }).filter((by) => by > 0)
  );
  const columns = () => grid.first().locator('thead th').evaluateAll((heads) => heads.map((head) => Math.round(head.getBoundingClientRect().width)));
  const off: string[] = [];
  for (const theme of THEMES) {
    for (const textSize of ['small', 'default', 'large']) {
      // UTC is the longer of the two written forms: it ends in Z.
      await store({ themeId: theme, textSize, timestamps: 'utc' });
      await page.reload();
      await expect(times.first()).toHaveText(/^\d{4}-\d\d-\d\d \d\d:\d\d:\d\dZ$/);
      await expect(grid.first()).toHaveCSS('table-layout', 'fixed');
      const past = await cut();
      if (past.length > 0) off.push(`${theme} ${textSize}: past by ${past.join(', ')}`);
    }
  }
  expect(off).toEqual([]);
  // Every table of the grid that has a time was read: failed jobs, alerts, workers and schedules.
  expect(await grid.filter({ has: page.locator('tbody td:nth-child(4) .relative-time') }).count()).toBeGreaterThanOrEqual(4);
  const [identity, , namespace] = await columns();
  expect(namespace).toBeLessThan(identity);

  // The tightest corner, at the narrowest container the grid is in force for: the last theme at Large text, as the loop left it.
  await page.setViewportSize({ width: 1204, height: 900 });
  await expect(grid.first()).toHaveCSS('table-layout', 'fixed');
  expect(await cut()).toEqual([]);
  expect(await page.locator('.table-wrap:has(table.ledger)').evaluateAll((wraps) => wraps.filter((wrap) => wrap.scrollWidth > wrap.clientWidth).length)).toBe(0);

  // Read as distances the grid keeps its four shares: namespace is as wide as identity, and the time a sixth.
  await store({ themeId: 'crna-prst', textSize: 'default', timestamps: 'relative' });
  await page.reload();
  await expect(times.first()).toHaveText(/ago$|^in |^now$/);
  const shares = await columns();
  expect(Math.abs(shares[0] - shares[2])).toBeLessThanOrEqual(1);
  expect(Math.abs(shares[3] - shares[0] / 2)).toBeLessThanOrEqual(1);
  await context.close();
});

test('a badge stands on the baseline of the name before it, and a disclosure\'s hint on its title\'s, in every text size', async ({ page }) => {
  await mockDashboard(page, { controls: true, schedules: [{ ...scheduleRow(30_000), origin: 'declared' }] });
  await page.route((url) => url.pathname.endsWith('/api/v1/events'), (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(paged([])) }));
  // The baseline is where an empty inline box set before an element's words comes to rest.
  const baseline = (element: Element) => {
    const probe = document.createElement('span');
    probe.style.cssText = 'display:inline-block;width:0;height:0';
    const words = [...element.childNodes].find((node) => node.nodeType === Node.TEXT_NODE && node.textContent!.trim())!;
    // In a flex box the probe would be an item of its own, so it goes in with the words.
    const line = document.createElement('span');
    words.replaceWith(line);
    line.append(probe, words);
    const at = probe.getBoundingClientRect().bottom;
    line.replaceWith(words);
    return at;
  };
  for (const textSize of ['small', 'default', 'large']) {
    await page.goto('about:blank');
    await page.addInitScript((textSize) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'crna-prst', textSize })), textSize);
    await page.goto('/#/schedules');
    await expect(page.locator('html')).toHaveAttribute('data-text-size', textSize);
    const cell = page.locator('table.data tbody td').first();
    await expect(cell.locator('.badge')).toHaveText('declared');
    expect(Math.abs(await cell.locator('a').evaluate(baseline) - await cell.locator('.badge').evaluate(baseline))).toBeLessThan(0.1);

    await page.goto('/#/namespaces/billing');
    const summary = page.locator('.focus-disclosure > summary', { hasText: 'No recorded changes' });
    const title = summary.locator('.disclosure-title');
    expect(Math.abs(await title.evaluate(baseline) - await summary.locator('.disclosure-hint').evaluate(baseline))).toBeLessThan(0.1);
    const middle = (element: Element) => { const box = element.getBoundingClientRect(); return box.top + box.height / 2; };
    expect(Math.abs(await title.evaluate(middle) - await summary.locator('.ic').evaluate(middle))).toBeLessThan(0.1);
    expect(Math.abs(await title.evaluate(middle) - await summary.evaluate(middle))).toBeLessThan(0.1);
  }
});

test('the wordmark closes on a drawn dot of the accent colour, on its baseline', async ({ page }) => {
  // A pale accent: set as a full stop, a dot this small reads as white on a screen that smooths text by subpixel.
  await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'jadran' })));
  await mockDashboard(page, { controls: true });
  await page.goto('/#/jobs');
  const brand = await page.locator('nav.side .brand').evaluate((brand) => {
    const dot = brand.querySelector('.brand-dot')!;
    const box = dot.getBoundingClientRect();
    // The baseline is where an empty inline box set in the wordmark comes to rest.
    const probe = document.createElement('span');
    probe.style.cssText = 'display:inline-block;width:0;height:0';
    dot.before(probe);
    const baseline = probe.getBoundingClientRect().bottom;
    probe.remove();
    return {
      glyph: dot.textContent,
      colour: getComputedStyle(dot).backgroundColor,
      mark: getComputedStyle(brand.querySelector('.brand-mark')!).color,
      round: Math.abs(box.width - box.height) < 0.5 && getComputedStyle(dot).borderRadius === '50%',
      onBaseline: Math.abs(box.bottom - baseline) < 0.5
    };
  });
  expect(brand).toEqual({ glyph: '', colour: 'rgb(94, 184, 248)', mark: 'rgb(94, 184, 248)', round: true, onBaseline: true });
});

test('a list is one flush panel: bands edge to edge, the pager at its foot naming its page, freshness in the page head', async ({ page }) => {
  await mockDashboard(page, { controls: true, jobs: firstLookJobs, namespaces: ['billing', 'shipping'] });
  // Two pages of workers.
  const workers = (ref: string, more: boolean) => ({ items: [workerRow(ref, '1.6.2+5c0ffee', 'active')], nextCursor: more ? 'second' : null, hasMore: more, totalCount: null });
  await page.route('**/api/v1/workers?*', (route) => route.fulfill({
    contentType: 'application/json',
    body: JSON.stringify(new URL(route.request().url()).searchParams.get('cursor') === 'second'
      ? workers('wrk_01a1b27e82e87edfb219e2785be47302', false)
      : workers('wrk_01a1b27e82e87edfb219e2785be47301', true))
  }));

  await page.goto('/#/jobs?ns=billing');
  const panel = page.locator('.panel.fill');
  await expect(panel.locator('table.data tbody tr').first()).toBeVisible();
  // Inside the panel's one-pixel border each band reaches both edges, the pager ends the panel, and the table's
  // first heading starts where the pager's first control does.
  const bands = await panel.evaluate((element) => {
    const box = element.getBoundingClientRect();
    const inset = (band: Element) => {
      const rect = band.getBoundingClientRect();
      return [Math.round(rect.left - box.left), Math.round(box.right - rect.right)];
    };
    const pager = element.querySelector('.pager')!;
    const heading = element.querySelector('th')!;
    return {
      first: inset(element.firstElementChild!),
      table: inset(element.querySelector('.table-wrap')!),
      pager: inset(pager),
      underPager: Math.round(box.bottom - pager.getBoundingClientRect().bottom),
      headingText: Math.round(heading.getBoundingClientRect().left + parseFloat(getComputedStyle(heading).paddingLeft) - box.left),
      // The column headings stand on the pager's colour, apart from the panel's own that the rows lie on.
      headingBand: getComputedStyle(heading).backgroundColor === getComputedStyle(pager).backgroundColor && getComputedStyle(heading).backgroundColor !== getComputedStyle(element).backgroundColor,
      firstStep: Math.round(pager.querySelector('button')!.getBoundingClientRect().left - box.left),
      // The two steps stand together, apart from the page they are followed by.
      stepsApart: Math.round(pager.querySelectorAll('button')[1].getBoundingClientRect().left - pager.querySelector('button')!.getBoundingClientRect().right),
      pageApart: Math.round(pager.querySelector('.pager-page')!.getBoundingClientRect().left - pager.querySelectorAll('button')[1].getBoundingClientRect().right)
    };
  });
  expect(bands).toEqual({ first: [1, 1], table: [1, 1], pager: [1, 1], underPager: 1, headingText: 17, headingBand: true, firstStep: 17, stepsApart: 4, pageApart: 10 });

  // The read's freshness stands in the page head, before the page's action, and nowhere in the panel.
  const head = page.locator('.page-head');
  const refresh = head.getByRole('button', { name: 'Refresh now' });
  await expect(refresh).toBeVisible();
  await expect(panel.getByRole('button', { name: 'Refresh now' })).toHaveCount(0);
  const enqueue = head.getByRole('link', { name: 'Enqueue job' });
  expect((await refresh.boundingBox())!.x).toBeLessThan((await enqueue.boundingBox())!.x);
  // A list that draws no grid shows none: a job name with no namespace to look it up in.
  await page.goto('/#/jobs?jobName=send-invoice');
  await expect(page.getByText('Select a namespace scope to filter by job name, or remove the job name filter.')).toBeVisible();
  await expect(head.getByRole('button', { name: 'Refresh now' })).toHaveCount(0);

  // The pager names the page it shows.
  await page.goto('/#/workers');
  const pager = page.getByRole('navigation', { name: 'Pagination' });
  await expect(pager).toContainText('Page 1');
  await pager.getByRole('button', { name: 'Next page' }).click();
  await expect(pager).toContainText('Page 2');
  await expect(page.locator('table.data tbody tr')).toHaveCount(1);
  await pager.getByRole('button', { name: 'Previous page' }).click();
  await expect(pager).toContainText('Page 1');
});

test('a list scrolls inside a tall window, and in a short one keeps room for its rows while the page scrolls', async ({ page }) => {
  const rows = Array.from({ length: 50 }, (_, at) => ({ ...firstLookJobs[0], jobRef: 'job_' + (at + 1).toString(16).padStart(32, '0') }));
  await mockDashboard(page, { controls: true, jobs: rows });
  await page.goto('/#/jobs');
  await expect(page.locator('table.data tbody tr')).toHaveCount(50);
  const measure = () => page.locator('.panel.fill').evaluate((panel) => {
    const wrap = panel.querySelector('.table-wrap')!;
    const box = panel.getBoundingClientRect();
    return {
      rows: Math.round(wrap.getBoundingClientRect().height),
      scrollsInside: wrap.scrollHeight > wrap.clientHeight,
      pagerInPanel: panel.querySelector('.pager')!.getBoundingClientRect().bottom <= box.bottom,
      insideWindow: box.bottom <= innerHeight
    };
  });
  expect(await measure()).toMatchObject({ scrollsInside: true, pagerInPanel: true, insideWindow: true });

  await page.setViewportSize({ width: 1280, height: 420 });
  const short = await measure();
  expect(short).toMatchObject({ scrollsInside: true, pagerInPanel: true, insideWindow: false });
  expect(short.rows).toBeGreaterThanOrEqual(200);
  const next = page.getByRole('button', { name: 'Next page' });
  await expect(next).not.toBeInViewport();
  await next.scrollIntoViewIfNeeded();
  await expect(next).toBeInViewport();
});

// How the toolbar's two zones and its search field lie: the zones' tops, the search field's width, whether the row
// spills past the panel, and whether the glass sits inside the field, at mid-height and clear of its text.
const toolbarLayout = (page: Page) => page.locator('.list-toolbar').evaluate((toolbar) => {
  const [choice, end = choice] = Array.from(toolbar.querySelectorAll('.toolbar-zone')).map((zone) => zone.getBoundingClientRect());
  const row = toolbar.querySelector('.toolbar-row')!;
  const controls = Array.from(row.querySelectorAll('.segmented, select, input:not([type="radio"]), .toolbar-toggle')).map((control) => control.getBoundingClientRect());
  const field = toolbar.querySelector('.toolbar-search input');
  const glass = toolbar.querySelector('.toolbar-search .ic')?.getBoundingClientRect();
  const box = field?.getBoundingClientRect();
  return {
    // One row: every control of both zones shares one middle line.
    oneRow: controls.every((control) => Math.abs(control.top + control.bottom - controls[0].top - controls[0].bottom) < 4),
    stacked: end.top >= choice.bottom,
    search: box ? Math.round(box.width) : null,
    spills: toolbar.scrollWidth > toolbar.clientWidth,
    glassInField: !!box && !!glass && glass.left > box.left && glass.right < box.left + parseFloat(getComputedStyle(field!).paddingLeft) && Math.abs(glass.top + glass.bottom - box.top - box.bottom) < 3
  };
});

// Each other list: its address, the group its main choice is in, a choice to make, and the read that choice sends.
const listChoices: Array<[string, string, string, string, string, string]> = [
  ['definitions', 'Status', 'Retired', 'definitions', 'status', 'retired'],
  ['namespaces', 'Status', 'Suspended', 'namespaces', 'status', 'suspended'],
  ['tenants', 'Status', 'Suspended', 'tenants', 'status', 'suspended'],
  ['workers', 'Status', 'Draining', 'workers', 'status', 'draining'],
  ['alerts', 'State', 'Acknowledged', 'alerts', 'acknowledgedOnly', 'true'],
  ['events', 'Subject', 'Worker', 'events', 'entity', 'worker'],
  ['schedules', 'Schedules shown', 'All', 'schedules', 'liveOnly', 'false'],
  ['calendars', 'Role', 'Occurrence', 'calendars', 'role', 'occurrence']
];
for (const [list, group, choice, read, parameter, value] of listChoices) {
  test(`the ${list} list filters on the server by a segment of its toolbar, which stays one row at a 1280px window`, async ({ page }) => {
    // Karst Stone sets the widest words.
    await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'kras' })));
    await mockDashboard(page, { controls: true });
    await page.goto(`/#/${list}`);
    const segments = page.getByRole('radiogroup', { name: group });
    await expect(segments.getByRole('radio').first()).toBeChecked();
    expect(await toolbarLayout(page)).toMatchObject({ oneRow: true, spills: false });

    const filtered = page.waitForRequest((request) => {
      const url = new URL(request.url());
      return url.pathname.endsWith(`/api/v1/${read}`) && url.searchParams.get(parameter) === value;
    });
    await segments.getByRole('radio', { name: choice, exact: true }).check();
    await filtered;
    await expect(segments.getByRole('radio', { name: choice, exact: true })).toBeChecked();
    await expect(segments.getByRole('radio').first()).not.toBeChecked();
  });
}

test('the schedules search needs a namespace, the tenants search and the tags drawer filter on the server', async ({ page }) => {
  await mockDashboard(page, { controls: true, namespaces: ['billing', 'shipping'] });
  await page.goto('/#/schedules');
  await expect(page.getByLabel('Job name')).toBeDisabled();
  await expect(page.getByLabel('Job name')).toHaveAttribute('placeholder', 'needs a namespace scope');

  await page.goto('/#/tenants');
  const searched = page.waitForRequest((request) => new URL(request.url()).searchParams.get('nameContains') === 'acme');
  await page.getByLabel('Search tenants').fill(' acme ');
  await page.getByLabel('Search tenants').press('Enter');
  await searched;
  const tagged = page.waitForRequest((request) => new URL(request.url()).searchParams.getAll('tag').includes('env:prod'));
  await page.getByRole('button', { name: /^Filters/ }).click();
  await page.getByLabel('Tags').fill('env:prod');
  await page.getByLabel('Tags').press('Enter');
  await tagged;
  await expect(page.getByRole('button', { name: 'Filters (2)' })).toHaveAttribute('aria-expanded', 'true');
});

test('on a phone the SQL drawer wraps its sentence and keeps its two controls on one line', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await scanned.find(([, state]) => state === 'the events feed with its filters and its SQL open')![2](page);
  const head = page.getByRole('region', { name: 'Operator view SQL' }).locator('.sql-drawer-head');
  const drawn = await head.evaluate((bar) => {
    const copy = bar.querySelector('.sql-drawer-actions button')!.getBoundingClientRect();
    const close = bar.querySelector('.sql-drawer-actions .iconly')!.getBoundingClientRect();
    const sentence = bar.querySelector(':scope > span:first-child')!;
    const line = parseFloat(getComputedStyle(bar).fontSize) * 1.5;
    return {
      oneLine: copy.height < line * 2, beside: close.left >= copy.right && close.top < copy.bottom, inside: close.right <= bar.getBoundingClientRect().right,
      wraps: sentence.getBoundingClientRect().height > line * 1.5, whole: sentence.scrollWidth <= sentence.clientWidth && getComputedStyle(sentence).textOverflow === 'clip'
    };
  });
  expect(drawn).toEqual({ oneLine: true, beside: true, inside: true, wraps: true, whole: true });
});

test('a filter shows on the Filters toggle alone: no chip appears and no row moves until the toggle is pressed', async ({ page }) => {
  const worker = workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active');
  await mockDashboard(page, { controls: true, workers: [worker], namespaces: ['billing', 'shipping'] });
  const state = () => page.locator('.panel.fill').evaluate((panel) => ({
    toggle: panel.querySelector('.toolbar-toggle')!.textContent!.trim(),
    lit: panel.querySelector('.toolbar-toggle')!.classList.contains('on'),
    open: panel.querySelector('.toolbar-toggle')!.getAttribute('aria-expanded'),
    chips: Array.from(panel.querySelectorAll('.af-chip')).map((chip) => chip.textContent!.replace(/\s+/g, ' ').trim()),
    tableTop: Math.round(panel.querySelector('.table-wrap, .state')!.getBoundingClientRect().top)
  }));

  // A list with no lesser filters has the toggle too. A segment chosen lights and counts it, and nothing else changes.
  await page.goto('/#/workers');
  await expect(page.getByText('host-1')).toBeVisible();
  const rest = await state();
  expect(rest).toMatchObject({ toggle: 'Filters', lit: false, open: 'false', chips: [] });
  await page.getByRole('radio', { name: 'Active', exact: true }).check();
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toBeVisible();
  expect(await state()).toEqual({ toggle: 'Filters (1)', lit: true, open: 'false', chips: [], tableTop: rest.tableTop });

  // A scope picked counts too, and still moves nothing.
  await page.goto('/#/workers?status=active&ns=billing');
  await expect(page.getByRole('button', { name: 'Filters (2)' })).toBeVisible();
  expect(await state()).toEqual({ toggle: 'Filters (2)', lit: true, open: 'false', chips: [], tableTop: rest.tableTop });

  // Pressed, the toggle lists each filter as a chip, and a chip removes its own.
  await page.getByRole('button', { name: 'Filters (2)' }).click();
  expect((await state()).chips).toEqual(['Namespace: billing', 'Status: active']);
  await page.getByTitle('Remove the Status filter').click();
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toHaveAttribute('aria-expanded', 'true');
  expect(page.url()).not.toContain('status=');
  await page.getByRole('button', { name: 'Clear all' }).click();
  await expect(page.getByRole('button', { name: 'Filters', exact: true })).toHaveAttribute('aria-expanded', 'true');
  await expect(page.getByText('No filters active')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Clear all' })).toHaveCount(0);

  // A filter that arrives by a link and has no field of its own is counted, shut, and found behind the toggle.
  await page.goto('/#/events?jobRef=job_019f71ce69e07b85bf41fc7bf0562502');
  await expect(page.getByRole('button', { name: 'Filters (1)' })).toHaveAttribute('aria-expanded', 'false');
  expect((await state()).chips).toEqual([]);
  await page.getByRole('button', { name: 'Filters (1)' }).click();
  await page.getByTitle('Remove the Job filter').click();
  await expect(page.getByRole('button', { name: 'Filters', exact: true })).toBeVisible();
  expect(page.url()).not.toContain('jobRef');
});

test.describe('the jobs toolbar', () => {
  for (const theme of THEMES) {
    test(`is one row at a 1280px window in the ${theme} theme, with a search field that keeps its width`, async ({ page }) => {
      await page.addInitScript(
        (chosen) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: chosen })),
        theme
      );
      await mockDashboard(page, { controls: true });
      await page.goto('/#/jobs');
      await expect(page.getByRole('radio', { name: 'All' })).toBeChecked();
      const layout = await toolbarLayout(page);
      expect(layout).toMatchObject({ oneRow: true, spills: false, glassInField: true });
      expect(layout.search!).toBeGreaterThanOrEqual(140);
    });
  }

  test('breaks into two rows before its search field or a toggle gives way', async ({ page }) => {
    await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'kras', textSize: 'large' })));
    await mockDashboard(page, { controls: true });
    await page.setViewportSize({ width: 1600, height: 900 });
    await page.goto('/#/jobs');
    await expect(page.getByRole('radio', { name: 'All' })).toBeChecked();
    // The room the row has left with the search at its narrowest, in whichever face the browser sets: a window one
    // pixel narrower than that leaves it none, wherever the face puts that width.
    const spare = await page.locator('.list-toolbar').evaluate((toolbar) => {
      const row = toolbar.querySelector('.toolbar-row')!;
      const [choice, end] = Array.from(toolbar.querySelectorAll('.toolbar-zone'));
      const parts = Array.from(end.children).map((part) =>
        part.matches('.toolbar-search') ? parseFloat(getComputedStyle(part).minWidth) : part.getBoundingClientRect().width);
      const narrowest = parts.reduce((sum, width) => sum + width, 0) + parseFloat(getComputedStyle(end).columnGap) * (parts.length - 1);
      const style = getComputedStyle(row);
      const inner = row.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
      return inner - choice.getBoundingClientRect().width - parseFloat(style.columnGap) - narrowest;
    });
    await page.setViewportSize({ width: 1600 - Math.ceil(spare) - 1, height: 900 });
    expect(await toolbarLayout(page)).toMatchObject({ stacked: true, spills: false, search: 230 });
    // A toggle keeps its words on one line: it is no taller than the picker beside the segments.
    const heights = await page.locator('.list-toolbar').evaluate((toolbar) =>
      ['.toolbar-toggle', 'select'].map((selector) => Math.round(toolbar.querySelector(selector)!.getBoundingClientRect().height)));
    expect(heights[0]).toBe(heights[1]);
  });

  // Karst Stone sets the widest words, and Large text the largest.
  for (const [theme, textSize] of [['crna-prst', 'default'], ['kras', 'default'], ['kras', 'large']]) {
    test(`shows each field's whole hint in the ${theme} theme at ${textSize} text`, async ({ page }) => {
      await page.addInitScript(([theme, textSize]) => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: theme, textSize })), [theme, textSize]);
      await mockDashboard(page, { controls: true, jobs: firstLookJobs });
      // How far each hint runs past its field, read by setting the hint as the field's own text.
      const cut = () => page.locator('.list-toolbar').evaluate((toolbar) => Array.from(toolbar.querySelectorAll<HTMLInputElement>('input[placeholder]')).map((field) => {
        const typed = field.value;
        field.value = field.placeholder;
        const over = field.scrollWidth - field.clientWidth;
        field.value = typed;
        return [field.placeholder, over];
      }).filter(([, over]) => over !== 0));

      await page.goto('/#/jobs');
      await page.getByRole('button', { name: 'Filters', exact: true }).click();
      await expect(page.getByLabel('Idempotency key')).toBeVisible();
      expect(await cut()).toEqual([]);
      // The longest hint a search carries.
      await page.goto('/#/tenants');
      await expect(page.getByLabel('Search tenants')).toHaveAttribute('placeholder', 'key, name or description');
      expect(await cut()).toEqual([]);
    });
  }

  test('on a phone gives each zone its own rows, its segments equal widths, and its list room for rows', async ({ page }) => {
    await page.addInitScript(() => localStorage.setItem('acta-appearance-v2', JSON.stringify({ themeId: 'kras', textSize: 'large' })));
    await mockDashboard(page, { controls: true, jobs: firstLookJobs });
    await page.setViewportSize({ width: 320, height: 700 });
    await page.goto('/#/jobs?ns=billing');
    await expect(page.getByRole('radio', { name: 'All' })).toBeChecked();
    expect(await toolbarLayout(page)).toMatchObject({ stacked: true, spills: false, glassInField: true });
    const segments = await page.getByRole('radiogroup', { name: 'Status' }).evaluate((group) => {
      const box = group.getBoundingClientRect();
      const widths = Array.from(group.querySelectorAll('label')).map((label) => Math.round(label.getBoundingClientRect().width));
      const words = Array.from(group.querySelectorAll('span')).every((span) => span.scrollWidth <= span.clientWidth);
      // The chosen segment's tint covers its whole cell, not its word alone.
      const chosen = group.querySelector('input:checked + span')!;
      const tinted = chosen.parentElement!.getBoundingClientRect().width - chosen.getBoundingClientRect().width <= 1.5;
      return { equal: new Set(widths).size === 1, fills: Math.round(box.width) === Math.round(group.parentElement!.clientWidth), words, tinted };
    });
    expect(segments).toEqual({ equal: true, fills: true, words: true, tinted: true });
    // The toolbar and the pager would leave the rows a sliver of this window: the list keeps its room and the page scrolls.
    expect((await page.locator('.panel.fill .table-wrap').boundingBox())!.height).toBeGreaterThanOrEqual(200);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  });
});

test('a marked row carries one wash of its colour across the whole row, under the pointer and as a card', async ({ page }) => {
  await mockDashboard(page, { controls: false, jobs: firstLookJobs });
  await page.goto('/#/jobs');
  const failed = page.locator('table.data tbody tr.trouble');
  await expect(failed).toHaveCount(1);
  const plain = page.locator('table.data tbody tr:not(.trouble)').first();
  const clear = 'rgba(0, 0, 0, 0)';
  const cells = (row: typeof failed) => row.locator('td').evaluateAll((tds) => [...new Set(tds.map((td) => getComputedStyle(td).backgroundColor))]);
  const washed = await cells(failed);
  expect(washed).toHaveLength(1);
  expect(washed[0]).not.toBe(clear);
  expect(await cells(plain)).toEqual([clear]);
  // Nothing is drawn down the first cell.
  await expect(failed.locator('td').first()).toHaveCSS('box-shadow', 'none');

  // Under the pointer a marked row is still told from a plain one.
  await plain.hover();
  await expect.poll(async () => (await cells(plain))[0]).not.toBe(clear);
  const hovered = (await cells(plain))[0];
  await failed.hover();
  await expect.poll(() => cells(failed)).not.toEqual(washed);
  const washedHover = await cells(failed);
  expect(washedHover).toHaveLength(1);
  expect(washedHover[0]).not.toBe(hovered);

  // A table that lists only the failed marks none of them.
  await page.goto('/');
  const failedJobs = page.getByRole('table', { name: 'Recent failed jobs' });
  await expect(failedJobs.locator('tbody tr').first()).toBeVisible();
  expect(await failedJobs.locator('tbody td').evaluateAll((tds) => [...new Set(tds.map((td) => getComputedStyle(td).backgroundColor))])).toEqual([clear]);

  // On a phone the row is a card, and the wash is the card's.
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/#/jobs');
  await expect(failed).toBeVisible();
  await page.mouse.move(0, 0);
  expect(await cells(failed)).toEqual([clear]);
  const card = (row: typeof failed) => row.evaluate((tr) => getComputedStyle(tr).backgroundColor);
  expect(await card(failed)).not.toBe(await card(plain));
});

test('appearance dialog stays usable at 320px by 500px with Large text', async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 500 });
  await mockDashboard(page, { controls: true });
  await page.goto('/');

  await page.getByRole('button', { name: 'Open navigation' }).click();
  await page.getByRole('button', { name: /Appearance/ }).click();

  const dialog = page.getByRole('dialog', { name: 'Appearance' });
  await expect(dialog).toBeVisible();
  await dialog.getByRole('radio', { name: 'Large' }).check();
  await expect(page.locator('html')).toHaveAttribute('data-text-size', 'large');
  const box = await dialog.boundingBox();
  expect(box!.width).toBeGreaterThanOrEqual(292);
  expect(box).not.toBeNull();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.y).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(320);
  expect(box!.y + box!.height).toBeLessThanOrEqual(500);

  await dialog.getByRole('button', { name: 'Restore defaults' }).scrollIntoViewIfNeeded();
  await dialog.getByRole('button', { name: 'Restore defaults' }).click();
  await expect(dialog.getByRole('radio', { name: 'Default' })).toBeChecked();
});

// The children of one parent, as the lineage read lists them; a time is seconds after the parent began.
const lineageStart = Date.parse('2026-07-14T08:00:00Z');
const lineageAt = (seconds: number) => new Date(lineageStart + seconds * 1000).toISOString();
const lineageChild = (n: number, childName: string, jobName: string, status: string, created: number, modified: number) => ({
  jobRef: 'job_019f9b3509487d1b911f202072c9e2' + n.toString(16).padStart(2, '0'), jobName, childName, status, createdAtUtc: lineageAt(created), modifiedAtUtc: lineageAt(modified)
});
const lineageChildren = [
  lineageChild(1, 'chapter-1', 'render-chapter', 'succeeded', 0.4, 1.0),
  lineageChild(2, 'chapter-2', 'render-chapter', 'succeeded', 0.4, 1.6),
  lineageChild(3, 'validate', 'validate-assets', 'failed', 0.2, 1.4),
  lineageChild(4, 'typeset', 'typeset-pdf', 'suspended', 0.3, 0.9),
  lineageChild(5, 'cover', 'render-cover-with-a-very-long-definition-name', 'executing', 0.5, 0.5),
  lineageChild(6, 'index', 'index-terms', 'ready', 0.6, 0.6),
  lineageChild(7, 'chapter-3', 'render-chapter', 'succeeded', 0.5, 2.2)
];
async function routeLineage(page: Page, children: unknown[] = lineageChildren, ancestors: unknown[] = []): Promise<void> {
  const parent = { ...job, kind: 'ordinary', version: 1, jobName: 'publish-manuscript', status: 'suspended', failureCount: 0, createdAtUtc: lineageAt(0), modifiedAtUtc: lineageAt(1) };
  await routeJobDetail(page, parent, { lineage: { job: parent, ancestors, ancestorsHasMore: false, children, childrenHasMore: false, steps: [], stepsHasMore: false, activeWait: null } });
}

test('the lineage opens as a diagram: this job beside its children on a recessed stage, each column under its heading, every wire meeting the middle of its node', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeLineage(page);
  await page.clock.setFixedTime(new Date(lineageStart + 8000));
  for (const textSize of ['default', 'large']) {
    await page.goto('about:blank');
    await page.addInitScript((stored) => localStorage.setItem('acta-appearance-v2', JSON.stringify(stored)), { themeId: 'crna-prst', textSize });
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto(`/#/jobs/${jobRef}?ns=billing`);
    await expect(page.locator('html')).toHaveAttribute('data-text-size', textSize);
    const panel = page.locator('#job-lineage-evidence');
    await expect(panel.getByRole('radio', { name: 'Diagram' })).toBeChecked();
    await expect(panel.getByRole('button', { name: /^validate/ })).toBeVisible();
    const drawn = await panel.locator('.stage').evaluate((stage) => {
      const middle = (box: DOMRect, edge: 'left' | 'right') => ({ x: box[edge], y: box.top + box.height / 2 });
      const off = (a: { x: number; y: number }, b: { x: number; y: number }) => Math.max(Math.abs(a.x - b.x), Math.abs(a.y - b.y));
      const parent = stage.querySelector('.parent')!;
      const nodes = [...stage.querySelectorAll('.children .lineage-node')];
      const wires = [...stage.querySelectorAll<SVGPathElement>('.wires path')];
      const ends = wires.map((wire) => {
        const at = (length: number) => wire.getPointAtLength(length).matrixTransform(wire.getScreenCTM()!);
        return { from: at(0), to: at(wire.getTotalLength()) };
      });
      const tone = (element: Element) => [...element.classList].find((name) => name.startsWith('t-'));
      return {
        names: nodes.map((node) => node.querySelector('.child-name')!.textContent),
        tones: wires.map(tone),
        // Every wire leaves the middle of the parent's right edge and enters the middle of its own node's left edge.
        leaves: Math.max(...ends.map((end) => off(end.from, middle(parent.getBoundingClientRect(), 'right')))),
        enters: Math.max(...ends.map((end, index) => off(end.to, middle(nodes[index].getBoundingClientRect(), 'left')))),
        heights: new Set(nodes.map((node) => Math.round(node.getBoundingClientRect().height))).size,
        // An empty inline block stands on the baseline of the text it follows. A cluster's capsule holds no job name.
        baselines: Math.max(...nodes.filter((node) => node.querySelector('.child-job')).map((node) => {
          const [name, ref] = ['.child-job', '.child-ref'].map((selector) => {
            const mark = node.querySelector(selector)!.appendChild(document.createElement('span'));
            mark.style.display = 'inline-block';
            const baseline = mark.getBoundingClientRect().bottom;
            mark.remove();
            return baseline;
          });
          return Math.abs(name - ref);
        })),
        dashed: wires.filter((wire) => getComputedStyle(wire).strokeDasharray !== 'none').map(tone),
        // A port takes its wire's colour, and the parent's the most pressing of them.
        ports: nodes.every((node, index) => getComputedStyle(node, '::before').backgroundColor === getComputedStyle(wires[index]).stroke),
        parentPort: getComputedStyle(parent.querySelector('.port')!).backgroundColor === getComputedStyle(wires[0]).stroke,
        heads: [...stage.querySelectorAll('.column-head')].map((head) => head.textContent!.trim()),
        times: nodes.map((node) => node.querySelector('.node-time')?.textContent ?? ''),
        portSize: getComputedStyle(nodes[0], '::before').width,
        diagram: stage.querySelector('.diagram')!.getBoundingClientRect().width,
        stage: stage.getBoundingClientRect().width,
        recessed: getComputedStyle(stage).backgroundColor !== getComputedStyle(parent).backgroundColor,
        moving: stage.getAnimations({ subtree: true }).length
      };
    });
    expect(drawn.names, textSize).toEqual(['validate', 'typeset', 'cover', 'index', '3 children']);
    // A capsule ends in the time its job took, or has been going; several drawn as one are no job.
    expect(drawn.heads, textSize).toEqual(['This job', 'Children 7']);
    expect(drawn.times, textSize).toEqual(['1.2 s', '7.7 s', '7.5 s', '7.4 s', '']);
    expect(drawn.tones, textSize).toEqual(['t-bad', 't-warn', 't-run', 't-neutral', 't-ok']);
    expect(drawn.leaves, textSize).toBeLessThan(1.5);
    expect(drawn.enters, textSize).toBeLessThan(1.5);
    expect(drawn.heights, textSize).toBe(1);
    // A capsule's job name and its reference stand on one baseline, each in its own face.
    expect(drawn.baselines, textSize).toBeLessThan(0.5);
    // Only an executing child's wire is dashed, and nothing on the stage moves by itself.
    expect(drawn.dashed, textSize).toEqual(['t-run']);
    expect(drawn.moving, textSize).toBe(0);
    expect(drawn.ports, textSize).toBe(true);
    expect(drawn.parentPort, textSize).toBe(true);
    expect(drawn.portSize, textSize).toBe('3px');
    // The diagram keeps its own width on a stage far wider than it.
    expect(drawn.diagram, textSize).toBeLessThan(640);
    expect(drawn.stage - drawn.diagram, textSize).toBeGreaterThan(300);
    expect(drawn.recessed, textSize).toBe(true);
  }
});

test('a lineage node lifts off its stage in every theme, on a ground of its own', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeLineage(page);
  for (const theme of THEMES) {
    await page.goto('about:blank');
    await page.addInitScript((stored) => localStorage.setItem('acta-appearance-v2', JSON.stringify(stored)), { themeId: theme });
    await page.goto(`/#/jobs/${jobRef}?ns=billing`);
    await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
    const node = page.locator('#job-lineage-evidence').getByRole('button', { name: /^typeset/ });
    await expect(node).toBeVisible();
    const look = () => node.evaluate((node) => ({ flat: getComputedStyle(node).boxShadow === 'none', card: getComputedStyle(node).backgroundColor, ground: getComputedStyle(node.closest('.stage')!).backgroundColor }));
    const resting = await look();
    expect(resting.flat, theme).toBe(false);
    expect(resting.card, theme).not.toBe('rgba(0, 0, 0, 0)');
    expect(resting.card, theme).not.toBe(resting.ground);
    await node.hover();
    expect((await look()).flat, theme).toBe(false);
  }
});

test('three succeeded children are drawn as one until asked for, and a selected child stays a node of its own when it succeeds', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeLineage(page);
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-lineage-evidence');
  const collapse = panel.getByRole('button', { name: 'Collapse succeeded' });
  const cluster = panel.getByRole('button', { name: /^3 children/ });
  await expect(cluster).toBeVisible();
  await expect(collapse).toHaveAttribute('aria-pressed', 'true');
  await expect(panel.getByRole('button', { name: /^chapter-1/ })).toHaveCount(0);

  // The cluster opens itself, from the keyboard too, whose place moves to the first child it held; the pill closes it again.
  await cluster.focus();
  await page.keyboard.press('Enter');
  await expect(panel.getByRole('button', { name: /^chapter-1/ })).toBeFocused();
  await expect(collapse).toHaveAttribute('aria-pressed', 'false');
  await collapse.click();
  await expect(cluster).toBeVisible();

  // The inspected child finishes: its node stays, and the cluster counts the others.
  const cover = panel.getByRole('button', { name: /^cover/ });
  await cover.click();
  await expect(panel.getByRole('region', { name: 'Selected child' })).toBeVisible();
  await routeLineage(page, lineageChildren.map((child) => (child.childName === 'cover' ? { ...child, status: 'succeeded', modifiedAtUtc: lineageAt(3) } : child)));
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(cover.locator('.badge')).toHaveText('succeeded');
  await expect(cover).toHaveAttribute('aria-pressed', 'true');
  await expect(panel.getByRole('region', { name: 'Selected child' })).toBeVisible();
  await expect(cluster).toBeVisible();

  // Two succeeded children are each drawn, and nothing offers to collapse them.
  await routeLineage(page, lineageChildren.slice(1));
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(panel.getByRole('button', { name: /^chapter-2/ })).toBeVisible();
  await expect(collapse).toHaveCount(0);

  // A cluster that is the last line before "Show more": asked for each one, the reader gets each one.
  const busy = Array.from({ length: 7 }, (_, n) => lineageChild(32 + n, 'page-' + n, 'render-page', 'executing', 1, 1));
  await routeLineage(page, [...busy, ...lineageChildren.filter((child) => child.status === 'succeeded')]);
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(panel.getByRole('group', { name: 'Children', exact: true }).getByRole('button')).toHaveCount(8);
  await cluster.click();
  await expect(panel.getByRole('group', { name: 'Children', exact: true }).getByRole('button')).toHaveCount(10);
  await expect(panel.getByRole('button', { name: 'Show fewer' })).toBeVisible();
});

test('the lineage filters say how many children each keeps, the bar gives each child its share, and four children need no filter', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeLineage(page);
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-lineage-evidence');
  const filters = panel.getByRole('group', { name: 'Child job filters' });
  const nodes = panel.getByRole('group', { name: 'Children', exact: true }).locator('.child-name');
  await expect(filters.getByRole('button')).toHaveText(['All (7)', 'Problems (1)', 'Active (3)']);
  const collapse = panel.getByRole('button', { name: 'Collapse succeeded' });
  await expect(collapse).toBeVisible();
  await filters.getByRole('button', { name: 'Problems (1)' }).click();
  await expect(nodes).toHaveText(['validate']);
  // A filter that keeps no succeeded child leaves nothing to collapse.
  await expect(collapse).toHaveCount(0);
  await filters.getByRole('button', { name: 'Active (3)' }).click();
  await expect(nodes).toHaveText(['typeset', 'cover', 'index']);
  await expect(filters.getByRole('button', { name: 'Active (3)' })).toHaveAttribute('aria-pressed', 'true');

  // Settled children first: three succeeded take three times the room of the one that failed.
  const bar = await panel.locator('.lineage-progress').evaluate((bar) => ({
    height: bar.getBoundingClientRect().height,
    shares: [...bar.children].map((share) => ({ tone: [...share.classList].find((name) => name.startsWith('t-')), width: share.getBoundingClientRect().width }))
  }));
  expect(bar.height).toBe(4);
  expect(bar.shares.map((share) => share.tone)).toEqual(['t-ok', 't-bad', 't-run', 't-warn', 't-neutral']);
  expect(bar.shares[0].width / bar.shares[1].width).toBeCloseTo(3, 1);

  await routeLineage(page, lineageChildren.slice(0, 4));
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(nodes).toHaveText(['validate', 'chapter-1', 'chapter-2', 'typeset']);
  await expect(filters).toHaveCount(0);
});

test('the waterfall draws each job from its start to its last change on one axis, and one still running up to now', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeLineage(page, [...lineageChildren, lineageChild(8, 'stamp', 'stamp-page', 'succeeded', 2, 2)]);
  await page.clock.setFixedTime(new Date(lineageStart + 8000));
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-lineage-evidence');
  await panel.getByRole('radio', { name: 'Waterfall' }).check();
  // The view chosen is the view the next job page opens in.
  await page.reload();
  await expect(panel.getByRole('radio', { name: 'Waterfall' })).toBeChecked();
  await panel.getByRole('button', { name: /4 children/ }).click();
  await expect(panel.locator('.lineage-line', { hasText: 'chapter-1' })).toBeFocused();

  const line = (name: string) => panel.locator('.lineage-line', { hasText: name });
  const drawn = (name: string) => line(name).evaluate((line) => {
    const lane = line.querySelector('.lane')!.getBoundingClientRect();
    const bar = line.querySelector('.bar')!;
    const box = bar.getBoundingClientRect();
    return {
      left: ((box.left - lane.left) / lane.width) * 100,
      width: (box.width / lane.width) * 100,
      pixels: box.width,
      short: lane.right - box.right,
      live: bar.classList.contains('live'),
      eased: getComputedStyle(bar).transitionDuration,
      elapsed: line.querySelector('.elapsed')!.textContent
    };
  });
  await expect(panel.locator('.axis')).toHaveText(/^0 s\s*8 s$/);
  const validate = await drawn('validate');
  expect(validate.left).toBeCloseTo(2.5, 0);
  expect(validate.width).toBeCloseTo(15, 0);
  expect(validate).toMatchObject({ live: false, elapsed: '1.2 s', eased: '0s' });
  // A child that has not finished runs to the end of the axis, and so does its parent.
  const cover = await drawn('cover');
  expect(cover.left).toBeCloseTo(6.25, 0);
  expect(Math.abs(cover.short)).toBeLessThan(1);
  expect(cover).toMatchObject({ live: true, elapsed: '7.5 s', eased: '0s' });
  expect(await drawn('This job')).toMatchObject({ live: true, elapsed: '8 s' });
  // A child that began and ended in one instant still shows where it lies.
  const stamp = await drawn('stamp');
  expect(stamp.left).toBeCloseTo(25, 0);
  expect(stamp.pixels).toBeGreaterThanOrEqual(3);
  expect(stamp.elapsed).toBe('<1 ms');

  await line('validate').click();
  await expect(line('validate')).toHaveAttribute('aria-pressed', 'true');
  await expect(panel.getByRole('region', { name: 'Selected child' })).toBeVisible();
});

test('on a phone the lineage stands in one column: the ancestors over this job, its children under it with no wires, and each waterfall bar under its job', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDashboard(page, { controls: false });
  // Two children their parent gave no name, of one definition: only their references tell them apart.
  const unnamed = [8, 9].map((n) => ({ ...lineageChild(n, '', 'render-appendix', 'ready', 0.7, 0.7), childName: null }));
  const ancestor = { ...lineageChild(64, '', 'n'.repeat(128), 'suspended', 0, 0), childName: null };
  await routeLineage(page, [...lineageChildren.slice(2, 6), ...unnamed], [ancestor]);
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-lineage-evidence');
  await expect(panel.getByRole('button', { name: /^validate/ })).toBeVisible();
  const stack = await panel.locator('.stage').evaluate((stage) => {
    const parent = stage.querySelector('.parent')!.getBoundingClientRect();
    const nodes = [...stage.querySelectorAll('.children .lineage-node')].map((node) => node.getBoundingClientRect());
    return {
      wires: getComputedStyle(stage.querySelector('.wires')!).display,
      over: stage.querySelector('a.lineage-node')!.getBoundingClientRect().bottom <= parent.top,
      under: nodes.every((node, index) => node.top >= (index ? nodes[index - 1].bottom : parent.bottom)),
      inset: nodes.every((node) => node.left > parent.left && node.right <= parent.right + 0.5),
      sideways: stage.scrollWidth - stage.clientWidth
    };
  });
  expect(stack).toEqual({ wires: 'none', over: true, under: true, inset: true, sideways: 0 });
  // An ancestor's name with nowhere to break is cut inside its capsule, and in the waterfall's path it wraps inside the panel.
  const inside = (link: Element) => link.getBoundingClientRect().right - link.closest('.panel')!.getBoundingClientRect().right;
  expect(await panel.locator('.stage').getByRole('link').evaluate(inside)).toBeLessThanOrEqual(0);

  await panel.getByRole('radio', { name: 'Waterfall' }).check();
  expect(await panel.getByRole('navigation', { name: 'Ancestor jobs' }).getByRole('link').evaluate(inside)).toBeLessThanOrEqual(0);
  const line = await panel.locator('.lineage-line', { hasText: 'cover' }).evaluate((line) => {
    const job = line.querySelector('.job')!.getBoundingClientRect();
    const lane = line.querySelector('.lane')!.getBoundingClientRect();
    const elapsed = line.querySelector('.elapsed')!.getBoundingClientRect();
    return { under: lane.top >= job.bottom, beside: elapsed.left >= lane.right && elapsed.top >= job.bottom, name: line.querySelector('.child-name')!.scrollWidth <= line.querySelector('.child-name')!.clientWidth, ref: getComputedStyle(line.querySelector('.child-ref')!).display };
  });
  expect(line).toEqual({ under: true, beside: true, name: true, ref: 'none' });
  // A child with no name of its own keeps its reference, and its job name is not cut for it.
  const nameless = await panel.locator('.lineage-line', { hasText: 'render-appendix' }).first().evaluate((line) => ({
    name: line.querySelector('.child-name')!.scrollWidth <= line.querySelector('.child-name')!.clientWidth,
    ref: line.querySelector('.child-ref')!.getBoundingClientRect().width > 0 && line.querySelector('.child-ref')!.getBoundingClientRect().right <= line.getBoundingClientRect().right
  }));
  expect(nameless).toEqual({ name: true, ref: true });
  expect(await page.locator('main').evaluate((main) => main.scrollWidth - main.clientWidth)).toBe(0);
});

test('Focus lineage loads selected children on demand and opens their children beside them', async ({ page }) => {
  const failedRef = 'job_019f9b3509487d1b911f202072c9e1a4';
  const branchRef = 'job_019f9b3509487d1b911f202072c9e1a5';
  const leafRef = 'job_019f9b3509487d1b911f202072c9e1a6';
  const parent = {
    ...job,
    kind: 'ordinary',
    version: 1,
    jobName: 'publish-manuscript',
    status: 'suspended',
    failureCount: 0,
    inputFormatId: 0,
    inputByteLength: null
  };
  // The page job has an ancestor of its own, and one of its two children has a child.
  const root = { ...parent, jobRef: 'job_019f9b3509487d1b911f202072c9e1a3', jobName: 'publish-catalog' };
  const failed = { ...parent, jobRef: failedRef, jobName: 'validate-assets', status: 'failed', parentJobRef: jobRef, hasChildren: false };
  const branch = { ...parent, jobRef: branchRef, jobName: 'typeset-pdf', parentJobRef: jobRef, hasChildren: true };
  const leaf = { ...parent, jobRef: leafRef, jobName: 'render-chapter', childName: 'chapter-1', status: 'executing', parentJobRef: branchRef, hasChildren: false };
  const detail = (row: typeof parent, children: typeof parent[], ancestors: typeof parent[] = []) => ({
    job: row, resultTypeName: null, maxAttemptsEffective: 3,
    checkpoints: paged([]), schedules: [], schedulesTotal: 0, workers: [], workersTotal: 0,
    explain: { headline: 'Waiting for child jobs.', reason: row.status === 'failed' ? 'Source asset is 96 DPI. This job requires 300 DPI.' : null, activeWait: null, lease: null, lastExecutedBy: null, steps: [], stepsHasMore: false, nextActions: [] },
    lineage: { job: row, ancestors, ancestorsHasMore: false, children, childrenHasMore: false, steps: [], stepsHasMore: false, activeWait: null }
  });
  const reads: string[] = [];
  await mockDashboard(page, { controls: false });
  const fixtures = new Map([[jobRef, detail(parent, [branch, failed], [root])], [failedRef, detail(failed, [], [root, parent])], [branchRef, detail(branch, [leaf], [root, parent])], [leafRef, detail(leaf, [], [root, parent, branch])]]);
  await page.route('**/api/v1/jobs/*/detail', async (route) => {
    const ref = new URL(route.request().url()).pathname.split('/').at(-2)!;
    reads.push(ref);
    const body = fixtures.get(ref);
    if (!body) return route.fallback();
    return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
  });
  await page.goto('/#/jobs/' + jobRef + '?ns=billing');
  await expect(page.getByRole('heading', { name: 'publish-manuscript' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'validate-assets' })).toBeVisible();
  expect(reads).toEqual([jobRef]);
  await expect(page.locator('#job-data')).toHaveCount(0);
  await expect(page.locator('#job-schedules')).toHaveCount(0);
  // The ancestor is a capsule that leads to its own page, and each column stands under its heading.
  const panel = page.locator('#job-lineage-evidence');
  const stage = panel.locator('.stage');
  await expect(stage.locator('.column-head')).toHaveText(['Parent', 'This job', 'Children 2']);
  await expect(stage.getByRole('link', { name: /^publish-catalog/ })).toHaveAttribute('href', `#/jobs/${root.jobRef}?ns=billing`);
  await page.getByRole('button', { name: 'Inspect failed child' }).click();
  const inspector = page.getByRole('region', { name: 'Selected child' });
  await expect(inspector).toContainText('96 DPI');
  expect(reads).toContain(failedRef);

  // A child that has children carries a port before it is selected. Selecting it opens them in a column beside this
  // job's children, which stay where they are.
  const typeset = stage.getByRole('button', { name: /^typeset-pdf/ });
  await expect(typeset.locator('.port')).toHaveCount(1);
  await expect(stage.getByRole('button', { name: /^validate-assets/ }).locator('.port')).toHaveCount(0);
  await typeset.click();
  const opened = stage.getByRole('group', { name: 'Children of typeset-pdf' });
  await expect(opened.getByRole('button', { name: /^chapter-1/ })).toBeVisible();
  await expect(stage.getByRole('button', { name: /^validate-assets/ })).toBeVisible();
  await expect(stage.locator('.column-head')).toHaveText(['Parent', 'This job', 'Children 2', 'Children of typeset-pdf 1']);
  await expect(inspector.getByRole('heading')).toHaveText('typeset-pdf');
  expect(page.url()).toContain('/jobs/' + jobRef);
  // Every wire enters the middle of its own capsule, the opened column's leave the middle of the child that opened
  // it, and the capsules of every column are equally tall: a link, this job's, and buttons with one line or two.
  const drawn = await stage.evaluate((stage) => {
    const middle = (box: DOMRect, edge: 'left' | 'right') => ({ x: box[edge], y: box.top + box.height / 2 });
    const off = (a: { x: number; y: number }, b: { x: number; y: number }) => Math.max(Math.abs(a.x - b.x), Math.abs(a.y - b.y));
    const end = (wire: SVGPathElement, length: number) => wire.getPointAtLength(length).matrixTransform(wire.getScreenCTM()!);
    const stacks = [...stage.querySelectorAll('.stack')].filter((stack) => stack.querySelector('.wires'));
    const selected = stage.querySelector('.lineage-node.selected')!.getBoundingClientRect();
    return {
      enters: Math.max(...stacks.flatMap((stack) => {
        const nodes = [...stack.querySelectorAll(':scope > .lineage-node')];
        return [...stack.querySelectorAll<SVGPathElement>('.wires path')].map((wire, index) => off(end(wire, wire.getTotalLength()), middle(nodes[index].getBoundingClientRect(), 'left')));
      })),
      leaves: Math.max(...[...stacks.at(-1)!.querySelectorAll<SVGPathElement>('.wires path')].map((wire) => off(end(wire, 0), middle(selected, 'right')))),
      wired: stacks.length,
      heights: new Set([...stage.querySelectorAll('.lineage-node')].map((node) => Math.round(node.getBoundingClientRect().height * 10))).size
    };
  });
  expect(drawn).toMatchObject({ wired: 3, heights: 1 });
  expect(drawn.enters).toBeLessThan(1.5);
  expect(drawn.leaves).toBeLessThan(1.5);
  expect(await violations(page)).toEqual([]);

  // The inspector shows the child selected last, and closing it steps back a generation.
  await opened.getByRole('button', { name: /^chapter-1/ }).click();
  await expect(inspector.getByRole('heading')).toHaveText('chapter-1');
  await expect(typeset).toHaveAttribute('aria-pressed', 'true');
  await inspector.getByRole('button', { name: 'Close child inspector' }).click();
  await expect(inspector.getByRole('heading')).toHaveText('typeset-pdf');
  await expect(opened).toBeVisible();
  await inspector.getByRole('button', { name: 'Close child inspector' }).click();
  await expect(opened).toHaveCount(0);
  await expect(inspector).toHaveCount(0);

  // The waterfall stands an opened child's children under it, a level in.
  await typeset.click();
  await expect(opened).toBeVisible();
  await panel.getByRole('radio', { name: 'Waterfall' }).check();
  const tree = await panel.evaluate((panel) => {
    const names = [...panel.querySelectorAll('.lineage-line .child-name')];
    const left = (name: string) => names.find((one) => one.textContent === name)!.getBoundingClientRect().left;
    return { order: names.map((one) => one.textContent), deeper: left('chapter-1') - left('typeset-pdf') };
  });
  expect(tree.order).toEqual(['This job', 'validate-assets', 'typeset-pdf', 'chapter-1']);
  expect(tree.deeper).toBeGreaterThan(8);
  await panel.getByRole('radio', { name: 'Diagram' }).check();

  // On a phone each generation stands under the one before it, a level further in.
  const desktop = page.viewportSize()!;
  await page.setViewportSize({ width: 390, height: 844 });
  const lefts = await stage.evaluate((stage) => [...stage.querySelectorAll('.stack')].map((stack) => Math.round(stack.querySelector('.lineage-node')!.getBoundingClientRect().left)));
  expect(lefts[1]).toBe(lefts[0]);
  expect(lefts[2]).toBeGreaterThan(lefts[1]);
  expect(lefts[3]).toBeGreaterThan(lefts[2]);
  await page.setViewportSize(desktop);

  // The status panel's failed child belongs to this job: inspecting it closes the column another child opened.
  await expect(opened).toBeVisible();
  await page.getByRole('button', { name: 'Inspect failed child' }).click();
  await expect(opened).toHaveCount(0);
  await expect(inspector).toContainText('96 DPI');
  expect(await violations(page)).toEqual([]);
});

test('a diagram draws the three nearest ancestors and counts the earlier ones, draws the lines past eight as one, and shows the end of columns its stage cannot hold', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  const chain = [1, 2, 3, 4, 5].map((n) => ({ ...lineageChild(80 + n, '', 'publish-level-' + n, 'suspended', 0, 0), childName: null }));
  const busy = Array.from({ length: 12 }, (_, n) => lineageChild(32 + n, 'page-' + n, 'render-page', 'executing', 1, 1));
  await routeLineage(page, busy, chain);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  const panel = page.locator('#job-lineage-evidence');
  const stage = panel.locator('.stage');
  await expect(stage.locator('.column-head')).toHaveText(['', 'Ancestor', 'Ancestor', 'Parent', 'This job', 'Children 12']);
  await expect(stage.locator('.earlier')).toHaveText('2 earlier ancestors');
  await expect(stage.getByRole('link')).toHaveText([/^publish-level-3/, /^publish-level-4/, /^publish-level-5/]);
  const scroll = await stage.evaluate((stage) => ({ over: stage.scrollWidth - stage.clientWidth, short: stage.scrollWidth - stage.clientWidth - stage.scrollLeft }));
  expect(scroll.over).toBeGreaterThan(0);
  expect(Math.abs(scroll.short)).toBeLessThan(1);

  // Eight lines and one for the four past them. Asked for each one, the reader gets each one, and the keyboard's
  // place moves to the first of them.
  const lines = panel.getByRole('group', { name: 'Children', exact: true }).getByRole('button');
  await expect(lines).toHaveCount(9);
  await expect(lines.last()).toHaveText(/^4 more/);
  await lines.last().click();
  await expect(lines).toHaveCount(12);
  await expect(panel.getByRole('button', { name: /^page-8/ })).toBeFocused();
  await panel.getByRole('button', { name: 'Show fewer' }).click();
  await expect(lines).toHaveCount(9);

  // Three ancestors of a list that goes no further: the first is the root, and none is earlier.
  await routeLineage(page, busy, chain.slice(2));
  await page.getByRole('button', { name: 'Refresh now' }).first().click();
  await expect(stage.locator('.column-head')).toHaveText(['Root', 'Ancestor', 'Parent', 'This job', 'Children 12']);
  await expect(stage.locator('.earlier')).toHaveCount(0);
});

test('compact references and relative dates expose complete values through keyboard inspection', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs/' + jobRef);
  const reference = page.locator('.entity-summary .jobref');
  await expect(reference.locator('.ref-head')).toHaveText('job');
  await expect(reference.locator('.ref-tail')).toHaveText('158384a3');
  await reference.focus();
  await page.keyboard.press('Enter');
  const fullValue = page.locator('.technical-popover:popover-open');
  await expect(fullValue).toContainText(jobRef);
  await expect(fullValue.getByRole('button', { name: 'Copy full reference' })).toBeVisible();
  await page.keyboard.press('Escape');
  // A disclosure's title is its section's heading, and a click on it opens the section.
  await page.getByRole('heading', { level: 2, name: 'Technical details' }).click();
  const created = page.locator('dl > div').filter({ has: page.locator('dt', { hasText: /^Created$/ }) });
  await created.getByRole('button', { name: /Show exact date and time/ }).click();
  await expect(page.locator('.technical-popover:popover-open')).toContainText(job.createdAtUtc);
  await page.keyboard.press('Escape');

  // A resting mouse shows the card just below its own reference, leaving hides it, and a click pins it.
  await reference.hover();
  const card = page.locator('.technical-popover:popover-open');
  await expect(card).toContainText(jobRef);
  const refBox = (await reference.boundingBox())!;
  const cardBox = (await card.boundingBox())!;
  expect(Math.abs(cardBox.x - refBox.x)).toBeLessThan(2);
  expect(cardBox.y - (refBox.y + refBox.height)).toBeGreaterThanOrEqual(0);
  expect(cardBox.y - (refBox.y + refBox.height)).toBeLessThan(12);
  await page.mouse.move(0, 0);
  await expect(card).toHaveCount(0);
  await reference.hover();
  await expect(card).toBeVisible();
  await reference.click();
  await page.mouse.move(0, 0);
  await page.waitForTimeout(300);
  await expect(card).toContainText(jobRef);
});

test('a date in a table sits under its column heading at the text size of its row', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto('/#/jobs');
  const time = page.locator('table.data tbody tr').first().getByRole('button', { name: /Show exact date and time/ }).first();
  const facts = await time.evaluate((button) => {
    const cell = button.closest('td')!;
    const heading = cell.closest('table')!.querySelectorAll('thead th')[(cell as HTMLTableCellElement).cellIndex];
    const textLeft = (element: Element) => {
      const range = document.createRange();
      range.selectNodeContents(element);
      return range.getBoundingClientRect().left;
    };
    return { offset: textLeft(button) - textLeft(heading), size: getComputedStyle(button).fontSize, cellSize: getComputedStyle(cell).fontSize };
  });
  expect(Math.abs(facts.offset)).toBeLessThan(1);
  expect(facts.size).toBe(facts.cellSize);
});

test('the freshness frame is reload and pause alone while a view is live, and gains a status cell when paused', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/#/jobs');
  const strip = page.locator('.page-head .freshness');
  await expect(strip.getByRole('button', { name: 'Pause live updates' })).toBeVisible();
  // Each cell reaches the frame's inner edges and the next cell, and a hairline parts two cells but never opens the frame.
  const measure = () => strip.evaluate((element) => {
    const box = element.getBoundingClientRect();
    const cells = Array.from(element.children).filter((cell) => !cell.classList.contains('sr-only'));
    const rects = cells.map((cell) => cell.getBoundingClientRect());
    return {
      cells: cells.map((cell) => cell.getAttribute('aria-label') ?? cell.textContent!.trim()),
      flush: rects.every((cell, at) => Math.abs(cell.top - box.top - 1) < 0.5 && Math.abs(box.bottom - cell.bottom - 1) < 0.5
        && Math.abs(cell.left - (at === 0 ? box.left + 1 : rects[at - 1].right)) < 0.5) && Math.abs(box.right - 1 - rects[rects.length - 1].right) < 0.5,
      hairlines: cells.map((cell) => parseFloat(getComputedStyle(cell).borderLeftWidth)),
      targets: rects.every((cell) => cell.width >= 24 && cell.height >= 24),
      moving: element.getAnimations({ subtree: true }).length,
      height: box.height,
      action: document.querySelector('.page-head .primary-action')!.getBoundingClientRect().height
    };
  });
  const live = await measure();
  expect(live).toMatchObject({ cells: ['Refresh now', 'Pause live updates'], flush: true, hairlines: [0, 1], targets: true, moving: 0 });
  // Beside the page's action the frame is that action's height.
  expect(Math.abs(live.height - live.action)).toBeLessThan(0.5);

  await strip.getByRole('button', { name: 'Pause live updates' }).click();
  await expect(strip.locator('.freshness-label')).toHaveText('Paused');
  expect(await measure()).toMatchObject({ cells: ['Paused', 'Refresh now', 'Resume live updates'], flush: true, hairlines: [0, 1, 1], targets: true });
  await expect(strip.locator('.freshness-mark')).toBeVisible();
  await strip.getByRole('button', { name: 'Resume live updates' }).click();
  await expect(strip.locator('.freshness-status')).toHaveCount(0);
});

test('on the events feed Refresh shows the read it starts, and a failed feed waits for the next poll that answers', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.clock.install({ time: new Date('2026-07-14T20:30:00Z') });
  const held: (() => void)[] = [];
  let events: 'answer' | 'hang' | 'fail' = 'answer';
  let refused = 0;
  await page.route('**/api/v1/events?*', async (route) => {
    if (events === 'hang') await new Promise<void>((resolve) => held.push(resolve));
    if (events === 'fail') {
      refused++;
      return route.fulfill({ status: 500, contentType: 'application/problem+json', body: JSON.stringify({ title: 'Store unavailable' }) });
    }
    await route.fallback();
  });
  await page.goto('/#/events');
  const strip = page.locator('.page-head .freshness');
  // Paused, the polled head reads nothing: what Refresh starts is the feed's own restart.
  await strip.getByRole('button', { name: 'Pause live updates' }).click();
  await expect(strip.locator('.freshness-status')).not.toHaveClass(/bad/);
  const reload = strip.getByRole('button', { name: 'Refresh now' });

  events = 'hang';
  await reload.click();
  await expect(reload).toHaveClass(/spinning/);
  events = 'answer';
  held.forEach((release) => release());
  await expect(reload).not.toHaveClass(/spinning/);

  // A failed restart is shown and not repeated: its own failure does not make the feed ask again.
  events = 'fail';
  await reload.click();
  await expect(strip.locator('.freshness-status')).toHaveClass(/bad/);
  const retry = page.locator('.panel.fill').getByRole('button', { name: 'Retry' });
  await expect(retry).toBeVisible();
  const asked = refused;
  await page.clock.runFor(3_000);
  expect(refused).toBe(asked);

  // Live again, the next poll that answers brings the feed back with nobody pressing Retry.
  events = 'answer';
  await strip.getByRole('button', { name: 'Resume live updates' }).click();
  await page.clock.runFor(30_000);
  await expect(retry).toHaveCount(0);
  await expect(page.locator('table.data tbody tr').first()).toBeVisible();
  await expect(strip.locator('.freshness-status')).toHaveCount(0);
});

test('the freshness frame shows nothing moving through a poll, and reload turns only for a read that takes a while', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  let hold: (() => void) | null = null;
  let slow = false;
  await page.route('**/api/v1/jobs?*', async (route) => {
    if (slow) await new Promise<void>((resolve) => (hold = resolve));
    await route.fallback();
  });
  await page.goto('/#/jobs');
  const strip = page.locator('.page-head .freshness');
  await expect(strip.getByRole('button', { name: 'Pause live updates' })).toBeVisible();
  const moving = () => strip.evaluate((frame) => frame.getAnimations({ subtree: true }).filter((animation) => animation.playState === 'running').length);

  // A read that hangs: reload turns until it answers. The turn starts after a moment, so a poll that answers at once
  // never shows it.
  slow = true;
  await strip.getByRole('button', { name: 'Refresh now' }).click();
  await expect.poll(moving).toBe(1);
  expect(await strip.locator('.spinning .ic').evaluate((icon) => getComputedStyle(icon).animationDelay)).toBe('0.15s');
  slow = false;
  hold!();
  await expect.poll(moving).toBe(0);
});

test('a read-only host has no column for the alert actions it cannot take', async ({ page }) => {
  const columns = () => page.locator('table.data thead th').count();
  await mockDashboard(page, { controls: true, alerts: [alertRow] });
  await page.goto('/#/alerts');
  await expect(page.getByRole('button', { name: 'Acknowledge' })).toBeVisible();
  const controlled = await columns();
  expect(await page.locator('table.data td.col-actions').count()).toBe(1);

  await mockDashboard(page, { controls: false, alerts: [alertRow] });
  await page.reload();
  await expect(page.getByText('Read only')).toBeVisible();
  await expect(page.locator('table.data tbody tr')).toHaveCount(1);
  expect(await columns()).toBe(controlled - 1);
  expect(await page.locator('table.data td.col-actions').count()).toBe(0);
});

test('the Alerts table keeps its actions in view at a 1440 px viewport', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockDashboard(page, { controls: true });
  const alert = {
    alertRef: 'alr_019f9b3509487d1b911f2020158384a3', severity: 'error', title: "Job 'send-invoice' failed",
    message: 'Terminal failure: the invoice provider refused the request after every attempt in its budget was spent.',
    jobNamespace: 'billing', jobRef, channelName: 'default', occurrenceCount: 1, deliveryStatus: 'delivered',
    createdAtUtc: job.createdAtUtc, acknowledgedAtUtc: null, resolvedAtUtc: null
  };
  await page.route('**/api/v1/alerts?*', (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(paged([alert])) }));
  await page.goto('/#/alerts?ns=billing');

  // The title and the message share the one cell that gives way, so the row's actions stay on screen.
  const wrap = page.locator('.table-wrap');
  const row = wrap.getByRole('row').filter({ has: page.getByRole('link', { name: alert.title }) });
  await expect(row).toContainText('Terminal failure');
  await expect(row.getByRole('button', { name: 'Resolve' })).toBeInViewport({ ratio: 1 });
  expect(await wrap.evaluate((element) => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
});

test('a paused job waiting on a signal keeps Resume in the Actions menu', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  const paused = { ...job, status: 'paused', failureCount: 0 };
  await page.route(`**/api/v1/jobs/${jobRef}/detail`, (route) => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      job: paused, resultTypeName: null, maxAttemptsEffective: 3,
      checkpoints: { items: [], nextCursor: null, hasMore: false, totalCount: 0 }, schedules: [], schedulesTotal: 0, workers: [], workersTotal: 0,
      explain: { headline: 'Paused while waiting for approval.', reason: null, activeWait: { kind: 'Signal', name: 'approval', dueAtUtc: null }, lease: null, lastExecutedBy: null, steps: [], stepsHasMore: false, nextActions: [] },
      lineage: { job: paused, ancestors: [], ancestorsHasMore: false, children: [], childrenHasMore: false, steps: [], stepsHasMore: false, activeWait: null }
    })
  }));
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  const status = page.getByRole('region', { name: 'Job status' });
  await expect(status.getByRole('button', { name: 'Resume' })).toHaveCount(0);
  await page.locator('.detail-actions > summary').click();
  await expect(page.locator('.detail-action-content').getByRole('button', { name: 'Resume' })).toBeVisible();
});

// The detail read for one job state, with everything else as the default fixture has it.
async function routeJobDetail(page: Page, row: Record<string, unknown>, extra: Record<string, unknown> = {}): Promise<void> {
  await page.route(`**/api/v1/jobs/${jobRef}/detail`, (route) => route.fulfill({
    status: 200,
    contentType: 'application/json',
    body: JSON.stringify({
      job: row, resultTypeName: null, maxAttemptsEffective: 5,
      checkpoints: { items: [], nextCursor: null, hasMore: false, totalCount: 0 }, schedules: [], schedulesTotal: 0, workers: [], workersTotal: 0,
      explain: { headline: 'Waiting.', reason: null, activeWait: null, lease: null, lastExecutedBy: null, steps: [], stepsHasMore: false, nextActions: [] },
      lineage: { job: row, ancestors: [], ancestorsHasMore: false, children: [], childrenHasMore: false, steps: [], stepsHasMore: false, activeWait: null },
      ...extra
    })
  }));
}

test('the status panel names the blocking job and the attempt budget left to a retrying job', async ({ page }) => {
  const blocker = 'job_019f9b3509487d1b911f202072c9e1b0';
  await mockDashboard(page, { controls: false });
  await routeJobDetail(page, { ...job, kind: 'ordinary', version: 1, status: 'blocked', blockedBehindJobRef: blocker, failureCount: 2 });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  const status = page.getByRole('region', { name: 'Job status' });
  await expect(status.getByRole('link', { name: blocker })).toHaveAttribute('href', new RegExp(blocker));
  await expect(status).toContainText('2 consecutive failures, fails permanently at 5');
});

test('a permanent job states its failures and budget per firing', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await routeJobDetail(page, { ...job, kind: 'permanent', version: 1, status: 'ready', failureCount: 1 });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  const status = page.getByRole('region', { name: 'Job status' });
  await expect(status).toContainText('1 consecutive failure in the latest firing, each firing gets 5 attempts');
  await expect(status).not.toContainText('Blocked behind');
});

test('a control in flight from the status panel holds the Actions menu too', async ({ page }) => {
  await mockDashboard(page, { controls: true, jobRow: { ...job, status: 'paused' } });
  let release!: () => void;
  const held = new Promise<void>((resolve) => (release = resolve));
  await page.route(`**/api/v1/jobs/${jobRef}/resume`, async (route) => {
    await held;
    await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ action: 'applied', status: 'ready' }) });
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.getByRole('region', { name: 'Job status' }).getByRole('button', { name: 'Resume' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Resume job' }).click();
  await page.locator('.detail-actions > summary').click();
  await expect(page.locator('.detail-action-content').getByRole('heading', { name: 'Job actions' })).toBeVisible();
  await expect(page.locator('.detail-action-content').getByRole('button', { name: 'Cancel job' })).toBeDisabled();
  release();
  await expect(page.locator('.detail-action-content').getByRole('button', { name: 'Cancel job' })).toBeEnabled();
});

test('a job paused from the Actions menu closes the menu over the Resume that takes its place', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  const row: Record<string, unknown> = { ...job, status: 'ready', failureCount: 0 };
  await routeJobDetail(page, row);
  await page.route(`**/api/v1/jobs/${jobRef}/pause`, (route) => {
    row.status = 'paused';
    return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ action: 'applied', status: 'paused' }) });
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  // The job page keeps its confirmation inside the menu, where the tenant and namespace pages keep theirs outside it.
  await page.locator('.detail-actions > summary').click();
  await page.locator('.detail-action-content').getByRole('button', { name: 'Pause' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Pause job' }).click();

  const status = page.getByRole('region', { name: 'Job status' });
  await expect(status.getByRole('button', { name: 'Resume' })).toBeVisible();
  await expect(page.locator('.detail-actions')).not.toHaveAttribute('open');
  await expect(status).toBeFocused();
});

test('a cancelled job with a child still running cancels its remaining descendants at the version the page read', async ({ page }) => {
  await mockDashboard(page, { controls: true });
  const row = { ...job, kind: 'ordinary', version: 7, status: 'cancelled', failureCount: 0 };
  const children = [lineageChild(1, 'chapter-1', 'render-chapter', 'cancelled', 0.4, 1.0), lineageChild(2, 'chapter-2', 'render-chapter', 'executing', 0.4, 0.4)];
  await routeJobDetail(page, row, { lineage: { job: row, ancestors: [], ancestorsHasMore: false, children, childrenHasMore: false, steps: [], stepsHasMore: false, activeWait: null } });
  const sent: unknown[] = [];
  await page.route(`**/api/v1/jobs/${jobRef}/cancel`, (route) => {
    sent.push({ method: route.request().method(), body: route.request().postDataJSON() });
    // The endpoint answers once its walk is over, so the page's next read shows the child cancelled.
    children[1].status = 'cancelled';
    return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ action: 'already-in-state', status: 'cancelled', version: 7 }) });
  });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await page.locator('.detail-actions > summary').click();
  const menu = page.locator('.detail-action-content');
  await expect(menu.getByRole('button', { name: 'Cancel job' })).toHaveCount(0);
  await menu.getByRole('button', { name: 'Cancel remaining descendants' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel remaining descendants' }).click();

  const status = page.getByRole('region', { name: 'Job status' });
  await expect(status).toContainText('Remaining descendants cancelled.');
  expect(sent).toEqual([{ method: 'POST', body: { expectedVersion: 7, reasonMessage: null } }]);
  // No descendant may remain now, so the action left the menu, which closed over it.
  await expect(page.locator('.detail-actions')).not.toHaveAttribute('open');
  await expect(status).toBeFocused();
  await expect(menu.getByRole('button', { name: 'Cancel remaining descendants' })).toHaveCount(0);
});

test("a failed job's Actions menu leaves out the job actions section when its one control sits beside the state", async ({ page }) => {
  await mockDashboard(page, { controls: true });
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);

  await expect(page.getByRole('region', { name: 'Job status' }).getByRole('button', { name: 'Run again' })).toBeVisible();
  await page.locator('.detail-actions > summary').click();
  const menu = page.locator('.detail-action-content');
  await expect(menu.getByRole('button', { name: 'Raise signal', exact: true })).toBeVisible();
  await expect(menu.getByRole('link', { name: 'Clone job', exact: true })).toBeVisible();
  await expect(menu.getByRole('heading', { name: 'Job actions' })).toHaveCount(0);
  // The left-out section leaves no gap: the signal form, the menu's first item, starts at the menu's padding.
  const gap = await menu.evaluate((content) => {
    const first = content.querySelector('#job-signals')!.getBoundingClientRect().top;
    return first - content.getBoundingClientRect().top - content.clientTop - parseFloat(getComputedStyle(content).paddingTop);
  });
  expect(Math.round(gap)).toBe(0);
});

test('going back to an execution link shows its timeline again', async ({ page }) => {
  await mockDashboard(page, { controls: false });
  await page.goto(`/#/jobs/${jobRef}?ns=billing&execution=1`);
  await expect(page.locator('#job-timeline')).toBeVisible();

  await page.locator('.hero-attempt').click();
  await expect(page).toHaveURL(/tab=executions/);
  await expect(page.locator('#job-timeline')).toBeHidden();
  await page.goBack();
  await expect(page.locator('#job-timeline')).toBeVisible();
});

test('a schedule past its evaluation envelope reads as overdue, a just-due one as active', async ({ page }) => {
  let agoMs = 10 * 60_000;
  await mockDashboard(page, { controls: false });
  await page.route('**/api/v1/schedules/billing/send-invoice/nightly', (route) => route.fulfill({
    status: 200, contentType: 'application/json', body: JSON.stringify({ origin: 'declared', tenantName: null, inputFormat: null, inputText: null, ...scheduleRow(agoMs) })
  }));
  await page.goto('/#/schedules/billing/send-invoice/nightly?ns=billing');
  const status = page.getByRole('region', { name: 'Schedule status' });
  await expect(status.getByRole('heading')).toHaveText('Overdue for evaluation');

  agoMs = 30_000;
  await page.reload();
  await expect(status.getByRole('heading')).toHaveText('Active and eligible to fire');
});

// Accessibility. axe-core reads each state below in each theme with the WCAG 2.2 A and AA rules, and a violation fails
// the suite. It finds what a machine can decide; the manual pass in DESIGN.md, "Verification", covers the rest. Each
// state names the route it is on, and a route with no state fails the suite.
const wcagRules = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'];

// What the scan may report and the suite lets through, each with its reason.
const allowed = [
  // A compact reference shows its type and last digits and is named with the whole reference, as DESIGN.md asks.
  // axe passes or fails it by theme, as it counts the clipped digits as shown or not.
  { rule: 'label-content-name-mismatch', target: '.jobref' }
];

async function violations(page: Page): Promise<string[]> {
  // An overlay fades in, and a colour read partway is neither end: every animation that has an end is taken to it.
  await page.evaluate(() => {
    for (const animation of document.getAnimations()) {
      if (Number.isFinite(animation.effect?.getComputedTiming().endTime)) animation.finish();
    }
  });
  const result = await new AxeBuilder({ page }).withTags(wcagRules).analyze();
  // A select that shows the system's arrow, or lets its text run under the app's chevron, is a finding of the scan too.
  const selects = await page.locator('select').evaluateAll((all) =>
    all
      .filter((select) => {
        const style = getComputedStyle(select);
        return style.appearance !== 'none' || !style.backgroundImage.includes('gradient') || parseFloat(style.paddingRight) < 24;
      })
      .map((select) => `select-chevron: ${select.getAttribute('aria-label') ?? select.closest('label')?.textContent?.trim().slice(0, 30) ?? select.className}`)
  );
  return result.violations
    .flatMap((violation) =>
      violation.nodes
        .map((node) => node.target.join(' '))
        .filter((target) => !allowed.some((entry) => entry.rule === violation.id && target.includes(entry.target)))
        .map((target) => `${violation.id}: ${target}`)
    )
    .concat(selects);
}

const openJob = async (page: Page, options: Parameters<typeof mockDashboard>[1] = { controls: true }) => {
  await mockDashboard(page, options);
  await page.goto(`/#/jobs/${jobRef}?ns=billing`);
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
};

// A definition with its performance read, a deployment marked, and the Values tables open, so one scan covers the charts
// and the tables.
const openDefinition = async (page: Page) => {
  await mockDashboard(page, { controls: true });
  await page.goto('/#/definitions/billing/send-invoice?ns=billing');
  await expect(page.getByRole('img', { name: /^Histogram of succeeded/ })).toBeVisible();
  await page.locator('.perf-values > summary').click();
  await expect(page.getByRole('table', { name: 'Succeeded execution durations per interval' })).toBeVisible();
  await expect(page.getByRole('table', { name: 'Deployments in this window' })).toBeVisible();
};

// The tightest rows: the targets in them stand closest, so each of these states holds two rows.
const tightestRows = { textSize: 'small', tableDensity: 'compact' };

// A state, the route it is on, how it is staged, and the settings it is scanned under beside the theme.
const scanned: Array<[RouteName, string, (page: Page) => Promise<void>, object?]> = [
  ['global', 'Global overview with a ledger in trouble, one unreachable and one quiet', async (page) => {
    await openFleet(page);
    await expect(page.getByRole('table').getByText('Unreachable')).toBeVisible();
    await expect(page.getByRole('heading', { name: 'Recent failed jobs' })).toBeVisible();
  }],
  ['global', 'the ledger list, open', async (page) => {
    await openFleet(page);
    await page.getByRole('button', { name: 'Ledger: All ledgers' }).click();
    await expect(page.getByRole('option', { name: /^us/ })).toContainText('Unreachable');
  }],
  ['overview', 'the overview with an outbox relay', async (page) => {
    await mockDashboard(page, { controls: true, quarantined: [...quarantinedRows] });
    await page.goto('/');
    await expect(page.getByRole('heading', { name: 'Outbox relays' })).toBeVisible();
  }],
  ['jobs', 'the jobs list', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
  }],
  ['jobs', 'the jobs list with a status chosen and its filters open', async (page) => {
    await mockDashboard(page, { controls: true, jobs: firstLookJobs });
    await page.goto('/#/jobs?status=failed&tags=env%3Aprod');
    await expect(page.getByRole('radio', { name: 'Failed' })).toBeChecked();
    await page.getByRole('button', { name: 'Filters (2)' }).click();
    await expect(page.getByLabel('Idempotency key')).toBeVisible();
    await expect(page.getByRole('button', { name: 'Clear all' })).toBeVisible();
  }],
  ['jobs', 'the jobs list with a rarer status picked and its SQL open', async (page) => {
    await mockDashboard(page, { controls: true, jobs: firstLookJobs });
    await page.goto('/#/jobs?status=blocked');
    await expect(page.getByLabel('More statuses')).toHaveValue('blocked');
    await page.getByRole('button', { name: 'View SQL' }).click();
    await expect(page.getByRole('region', { name: 'Operator view SQL' })).toContainText("status = 'blocked'");
  }],
  ['job-detail', 'a job with its activity open', async (page) => {
    await openJob(page);
    await page.locator('#job-activity > summary').click();
    await expect(page.locator('.rail-code')).toHaveText('job.failed');
  }],
  ['job-detail', "a job's lineage diagram, a failed, an executing and a clustered child among its nodes", async (page) => {
    await mockDashboard(page, { controls: false });
    await routeLineage(page);
    await page.goto(`/#/jobs/${jobRef}?ns=billing`);
    const panel = page.locator('#job-lineage-evidence');
    await expect(panel.getByRole('button', { name: /^cover.*executing/ })).toBeVisible();
    await expect(panel.getByRole('button', { name: /^3 children/ })).toBeVisible();
    await panel.getByRole('button', { name: /^validate/ }).click();
    await expect(page.getByRole('region', { name: 'Selected child' })).toBeVisible();
  }],
  ['job-detail', "a job's lineage waterfall with a child selected", async (page) => {
    await mockDashboard(page, { controls: false });
    await routeLineage(page);
    await page.goto(`/#/jobs/${jobRef}?ns=billing`);
    const panel = page.locator('#job-lineage-evidence');
    await panel.getByRole('radio', { name: 'Waterfall' }).check();
    await panel.locator('.lineage-line', { hasText: 'cover' }).click();
    await expect(page.getByRole('region', { name: 'Selected child' })).toBeVisible();
  }],
  ['job-detail', "a job's steps lines", async (page) => {
    await openJob(page, { controls: true, ...retried });
    await page.locator('#job-activity > summary').click();
    await expect(page.locator('#attempt-1 .timeline-steps').getByRole('button', { name: '+2 earlier steps' })).toBeVisible();
  }],
  ['job-detail', "a step's idempotency key card", async (page) => {
    await openJob(page, { controls: true, ...retried });
    await page.locator('#job-activity > summary').click();
    await page.getByRole('button', { name: 'send-receipt. Show idempotency key.' }).click();
    await expect(page.locator('.technical-popover:popover-open').getByRole('button', { name: 'Copy idempotency key' })).toBeVisible();
  }],
  ['job-detail', 'a job\'s Actions menu', async (page) => {
    await openJob(page, { controls: true, jobRow: { ...job, status: 'paused' } });
    await page.locator('.detail-actions > summary').click();
    await expect(page.getByRole('button', { name: 'Cancel job', exact: true })).toBeVisible();
  }],
  ['job-detail', 'a confirmation', async (page) => {
    await openJob(page);
    await page.getByRole('button', { name: 'Run again', exact: true }).click();
    await expect(page.getByRole('dialog')).toBeVisible();
  }],
  ['job-detail', "a finished job's checkpoints with a Clear action", async (page) => {
    await openJob(page, { controls: true, checkpoints: [approvalSignal] });
    await page.locator('#job-data > summary').click();
    await expect(page.getByRole('button', { name: 'Clear signal approval' })).toBeVisible();
  }],
  ['job-detail', 'a result over the display limit', async (page) => {
    await openJob(page, { controls: true, jobRow: { ...job, status: 'succeeded', resultFormatId: 2, resultByteLength: 12 * 1048576 } });
    await expect(page.getByRole('button', { name: 'Download result' })).toBeVisible();
  }],
  ['job-detail', "a checkpoint's value, opened", async (page) => {
    await openJob(page, { controls: true, checkpoints: [approvalSignal] });
    await page.locator('#job-data > summary').click();
    await page.getByRole('table', { name: 'Job checkpoints' }).locator('summary').click();
    await expect(page.getByText('"approved": false')).toBeVisible();
  }],
  ['job-detail', 'the signal form', async (page) => {
    await openJob(page);
    await page.locator('.detail-actions > summary').click();
    await page.getByRole('button', { name: 'Raise signal' }).click();
    await expect(page.getByLabel('Signal name')).toBeVisible();
  }],
  ['job-detail', 'a job read by a reader', async (page) => {
    await openJob(page, { controls: true, permissions: ['acta.read'] });
    await expect(page.locator('.mode-chip')).toBeVisible();
  }],
  ['job-detail', 'a job that is not found', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs/not-a-ref');
    await expect(page.getByText('Job not-a-ref not found.')).toBeVisible();
  }],
  ['not-found', 'a route that is not found', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/reports');
    await expect(page.getByText('The dashboard route in this URL does not exist.')).toBeVisible();
    // The screen reads nothing; the read-only chip shows the shell's own read has answered.
    await expect(page.locator('.mode-chip')).toBeVisible();
  }],
  ['overview', 'quick search', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/');
    await page.keyboard.press('Control+k');
    await page.getByRole('combobox', { name: 'Quick search' }).fill('send');
    await expect(page.getByRole('option', { name: /send-invoice/ })).toBeVisible();
  }],
  ['jobs', 'the appearance dialog', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
    await page.getByRole('button', { name: 'Appearance', exact: true }).click();
    await expect(page.getByRole('dialog', { name: 'Appearance' })).toBeVisible();
  }],
  ['jobs', 'the appearance dialog with a custom theme in its list', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs');
    await page.getByRole('button', { name: 'Appearance', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Edit Nord' })).toBeVisible();
  }, { customThemes: [{ id: 'custom-1', name: 'Nord', base: '#1c212b', accents: ['#88c0d0'] }] }],
  ['jobs', 'the appearance dialog with its theme editor refusing a theme', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs');
    await page.getByRole('button', { name: 'Appearance', exact: true }).click();
    await page.getByRole('button', { name: 'New theme' }).click();
    await page.getByRole('textbox', { name: 'New theme' }).fill('{ "name": "Nord" }');
    await page.getByRole('button', { name: 'Save' }).click();
    await expect(page.getByRole('alert')).toBeVisible();
  }],
  ['jobs', 'the jobs list with its times written out', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
    await expect(page.locator('table.data').getByRole('button', { name: /Z\. Show exact date and time\.$/ }).first()).toBeVisible();
  }, { timestamps: 'utc' }],
  ['jobs', 'the jobs list at Small text and Compact density', async (page) => {
    await mockDashboard(page, { controls: true, jobs: firstLookJobs });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: firstLookJobs[1].jobRef })).toBeVisible();
    await expect(page.locator('html')).toHaveAttribute('data-table-density', 'compact');
    await expect(page.locator('html')).toHaveAttribute('data-text-size', 'small');
  }, tightestRows],
  ['alerts', 'the alerts list at Small text and Compact density', async (page) => {
    await mockDashboard(page, { controls: true, alerts: [alertRow, { ...alertRow, alertRef: 'alr_019f9b3508007e4dbfd13d9d20bc81f5' }] });
    await page.goto('/#/alerts?ns=billing');
    await expect(page.getByRole('link', { name: alertRow.title })).toHaveCount(2);
    await expect(page.locator('html')).toHaveAttribute('data-table-density', 'compact');
    await expect(page.locator('html')).toHaveAttribute('data-text-size', 'small');
  }, tightestRows],
  ['enqueue', 'the enqueue form with its job picker open', async (page) => {
    await mockDashboard(page, { controls: true, catalogPages: true });
    await page.goto('/#/enqueue?ns=billing');
    await page.getByRole('button', { name: 'Job name' }).click();
    await expect(page.getByRole('option', { name: 'send-invoice' })).toBeVisible();
  }],
  ['enqueue', 'the enqueue form after a send', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/enqueue?ns=billing&jobName=send-invoice');
    await page.getByRole('button', { name: 'Enqueue job' }).click();
    await expect(page.locator('.control-message')).toContainText('Job enqueued.');
  }],
  ['events', 'the events feed', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/events?ns=billing');
    await expect(page.locator('table.data').getByRole('button', { name: /^Show full details/ })).toContainText('Invoice provider timed out.');
  }],
  ['events', 'the events feed with a named subject and an addressed job', async (page) => {
    const quiet = { jobRef: null, workerRef: null, executionNumber: null, durationMs: null, message: null, detailsText: null };
    await mockDashboard(page, {
      controls: true,
      feedEvents: [
        { ...event, ...quiet, eventId: '91', eventCode: 'definition.overrides-updated', entity: 'definition', entityId: '12', subject: 'billing/send-invoice' },
        { ...event, subject: jobAddress, jobRef: jobAddress }
      ]
    });
    await page.goto('/#/events?ns=billing');
    await expect(page.getByRole('link', { name: jobAddress, exact: true })).toBeVisible();
  }],
  ['definitions', 'the definitions list', async (page) => {
    await mockDashboard(page, { controls: true, definitions: firstLookDefinitions });
    await page.goto('/#/definitions');
    await expect(page.getByRole('link', { name: 'ship-order', exact: true })).toBeVisible();
  }],
  ['definition-detail', 'a definition and its performance', openDefinition],
  ['definition-detail', 'a definition\'s failed executions', async (page) => {
    await openDefinition(page);
    await page.getByRole('radio', { name: 'Failed' }).check();
    await expect(page.getByRole('img', { name: /^Histogram of failed/ })).toBeVisible();
  }],
  ['calendars', 'the calendars list', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/calendars?ns=billing');
    await expect(page.getByRole('link', { name: 'office-hours', exact: true })).toBeVisible();
  }],
  ['calendar-detail', 'a draft calendar version', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/calendars/sys/office-hours?ns=billing&v=3');
    await expect(page.getByRole('heading', { name: 'Version 3 definition' })).toBeVisible();
  }],
  ['calendar-detail', 'a draft calendar version that drops a window', async (page) => {
    await mockDashboard(page, { controls: true });
    const preview = officeHoursPreview(3);
    await page.route('**/api/v1/calendars/sys/office-hours/preview*', (route) => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ ...preview, currentWindows: [preview.currentWindows[0], { startUtc: '2026-07-19T07:00:00Z', endUtc: '2026-07-19T15:00:00Z' }, preview.currentWindows[1]] })
    }));
    await page.goto('/#/calendars/sys/office-hours?ns=billing&v=3');
    await expect(page.locator('.preview-runs li.removed')).toHaveCount(1);
  }],
  ['calendar-detail', 'a calendar publication', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/calendars/sys/office-hours?ns=billing&v=3');
    await page.getByRole('button', { name: 'Publish version 3' }).click();
    await expect(page.getByRole('dialog')).toBeVisible();
  }],
  ['calendar-detail', 'a calendar with no current version', async (page) => {
    await mockDashboard(page, { controls: true });
    // A family nobody has published yet: its one version is a draft.
    const family = officeHours(3);
    const draft = { ...calendarVersions[0], version: 1 };
    await page.route('**/api/v1/calendars/sys/office-hours/detail*', (route) => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({
        ...family,
        calendar: { ...family.calendar, currentVersion: null, latestVersion: 1, shownVersion: 1, shownStatus: 'draft' },
        versions: { items: [draft], nextCursor: null, hasMore: false, totalCount: 1 }
      })
    }));
    await page.route('**/api/v1/calendars/sys/office-hours/preview*', (route) => route.fulfill({
      status: 200, contentType: 'application/json', body: JSON.stringify({ ...officeHoursPreview(3), version: 1, currentVersion: null, currentWindows: [] })
    }));
    await page.goto('/#/calendars/sys/office-hours?ns=billing&v=1');
    await expect(page.getByRole('heading', { name: 'No version is current' })).toBeVisible();
    await expect(page.getByText('all 3 windows ahead are new')).toBeVisible();
    await expect(page.locator('.preview-runs li')).toHaveCount(3);
  }],
  ['calendar-detail', 'a new calendar', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/calendars/sys/new-hours?role=availability');
    await expect(page.getByRole('button', { name: /Save as version/ })).toBeVisible();
  }],
  ['alerts', 'the alerts list', async (page) => {
    await mockDashboard(page, { controls: true, alerts: [alertRow] });
    await page.goto('/#/alerts?ns=billing');
    await expect(page.getByRole('link', { name: alertRow.title })).toBeVisible();
  }],
  ['alert-detail', 'an alert', async (page) => {
    await mockDashboard(page, { controls: true, alerts: [alertRow] });
    await page.goto(`/#/alerts/${alertRow.alertRef}?ns=billing`);
    await expect(page.getByRole('region', { name: 'What happened' })).toBeVisible();
  }],
  ['events', 'the events feed with its filters and its SQL open', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/events?entity=job&eventCode=job.failed');
    await expect(page.getByRole('radio', { name: 'Job', exact: true })).toBeChecked();
    await page.getByRole('button', { name: 'Filters (2)' }).click();
    await expect(page.getByLabel('From', { exact: true })).toBeVisible();
    await page.getByRole('button', { name: 'View SQL' }).click();
    await expect(page.getByRole('region', { name: 'Operator view SQL' })).toContainText('job.failed');
  }],
  ['alerts', 'the alerts list with a severity picked', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/alerts?sev=error');
    await expect(page.getByLabel('Severity at least')).toHaveValue('error');
    await expect(page.getByRole('radio', { name: 'Unacknowledged' })).toBeChecked();
  }],
  ['schedules', 'the schedules list', async (page) => {
    await mockDashboard(page, { controls: true, schedules: [scheduleRow(30_000)] });
    await page.goto('/#/schedules?ns=billing');
    await expect(page.getByRole('link', { name: 'nightly', exact: true })).toBeVisible();
  }],
  ['schedule-detail', 'a schedule', async (page) => {
    await mockDashboard(page, { controls: true, schedules: [scheduleRow(30_000)] });
    await page.goto('/#/schedules/billing/send-invoice/nightly?ns=billing');
    await expect(page.getByRole('region', { name: 'Schedule status' })).toBeVisible();
  }],
  ['workers', 'the workers list with its filters open and none active', async (page) => {
    await mockDashboard(page, { controls: false, workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')], namespaces: ['billing', 'shipping'] });
    await page.goto('/#/workers');
    await page.getByRole('button', { name: 'Filters', exact: true }).click();
    await expect(page.getByText('No filters active')).toBeVisible();
  }],
  ['workers', 'the workers list', async (page) => {
    await mockDashboard(page, { controls: false, workers: [workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active')] });
    await page.goto('/#/workers?ns=billing');
    await expect(page.getByText('host-1')).toBeVisible();
  }],
  ['worker-detail', 'a worker', async (page) => {
    const worker = workerRow('wrk_01a1b27e82e87edfb219e2785be47301', '1.6.2+5c0ffee', 'active');
    await mockDashboard(page, { controls: false, workers: [worker] });
    await page.goto(`/#/workers/${worker.workerRef}?ns=billing`);
    await expect(page.getByRole('region', { name: 'Worker health' })).toBeVisible();
  }],
  ['namespaces', 'the namespaces list', async (page) => {
    await mockDashboard(page, { controls: true, namespaces: ['billing', 'shipping', 'sys'] });
    await page.goto('/#/namespaces');
    await expect(page.getByRole('link', { name: 'sys', exact: true })).toBeVisible();
  }],
  ['namespace-detail', 'a namespace', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/namespaces/billing?ns=billing');
    await expect(page.getByRole('region', { name: 'Current availability' })).toBeVisible();
  }],
  ['tenants', 'the tenants list', async (page) => {
    await mockDashboard(page, { controls: true, tenants: tenantRows });
    await page.goto('/#/tenants');
    await expect(page.getByRole('link', { name: 'acme-industries', exact: true })).toBeVisible();
  }],
  ['tenant-detail', 'a tenant', async (page) => {
    await mockDashboard(page, { controls: true, tenants: tenantRows });
    await page.goto('/#/tenants/acme-industries');
    await expect(page.getByRole('region', { name: 'Current availability' })).toBeVisible();
  }],
  ['tenant-new', 'the tenant registration form', async (page) => {
    await mockDashboard(page, { controls: true });
    await page.goto('/#/register-tenant');
    await expect(page.getByLabel('Tenant name')).toBeEnabled();
  }],
  ['jobs', 'an ended session', async (page) => {
    let ended = false;
    await mockDashboard(page, { controls: true, sessionEnded: () => ended });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
    ended = true;
    await page.getByRole('button', { name: 'Refresh now' }).first().click();
    await expect(page.getByRole('alert')).toContainText('Session ended');
  }],
  ['jobs', 'a backend that stopped answering', async (page) => {
    let down = false;
    await mockDashboard(page, { controls: true, offline: () => down });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
    down = true;
    await page.getByRole('button', { name: 'Refresh now' }).first().click();
    await expect(page.locator('.host-strip')).toContainText('Backend offline');
  }],
  ['jobs', 'the sidebar collapsed to its rail', async (page) => {
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs');
    await expect(page.getByRole('link', { name: jobRef }).first()).toBeVisible();
    await page.getByRole('button', { name: 'Collapse sidebar' }).click();
    await expect(page.getByRole('button', { name: 'Expand sidebar' })).toBeVisible();
  }],
  ['jobs', 'the navigation drawer open on a phone', async (page) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await mockDashboard(page, { controls: false });
    await page.goto('/#/jobs?ns=billing');
    await page.getByRole('button', { name: 'Open navigation' }).click();
    await expect(page.getByRole('link', { name: 'Schedules', exact: true })).toBeVisible();
  }],
  ['jobs', 'the jobs list on a phone', async (page) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await mockDashboard(page, { controls: true });
    await page.goto('/#/jobs?ns=billing');
    await expect(page.getByRole('link', { name: /send-invoice/ })).toBeVisible();
  }],
  ['schedules', 'the schedules list on a phone, a paused one among its cards', async (page) => {
    await page.setViewportSize({ width: 390, height: 844 });
    const paused = { ...scheduleRow(30_000), scheduleName: 'paused', status: 'paused', pausedUntilUtc: new Date(Date.now() + 190 * 60_000).toISOString() };
    await mockDashboard(page, { controls: true, schedules: [scheduleRow(30_000), paused] });
    await page.goto('/#/schedules?ns=billing');
    await expect(page.getByText('resumes')).toBeVisible();
  }],
  ['alerts', 'the alerts list on a phone, its actions in the card', async (page) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await mockDashboard(page, { controls: true, alerts: [alertRow] });
    await page.goto('/#/alerts');
    await expect(page.getByRole('button', { name: 'Acknowledge' })).toBeVisible();
  }]
];

test('a page that is one form shows the note on what it does under the form, and its result as a plain link', async ({ page }) => {
  await scanned.find(([, state]) => state === 'the enqueue form after a send')![2](page);
  const rows = page.locator('.detail-main > section');
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(1).getByRole('heading', { name: 'Notes' })).toBeVisible();
  await expect(rows.nth(1)).toContainText('a repeat with the same key returns the existing job');
  await expect(page.locator('.control-message').getByRole('link')).toHaveText('Open job');

  // The first registration creates the tenant; a repeat finds it there.
  let registrations = 0;
  await page.route('**/api/v1/tenants', (route) => (route.request().method() === 'POST'
    ? route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ tenantName: 'new-corp', action: registrations++ === 0 ? 'applied' : 'already-in-state' }),
    })
    : route.fallback()));
  await page.goto('/#/register-tenant');
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(1).getByRole('heading', { name: 'What happens next' })).toBeVisible();
  await expect(rows.nth(1)).toContainText('A name that is already registered is left as it is');
  await page.getByLabel('Tenant name').fill('new-corp');
  await page.getByRole('button', { name: 'Register tenant' }).click();
  await expect(page.locator('.control-message')).toContainText('Tenant new-corp registered.');
  await expect(page.locator('.control-message').getByRole('link')).toHaveText('Open tenant');
  await page.getByLabel('Tenant name').fill('new-corp');
  await page.getByRole('button', { name: 'Register tenant' }).click();
  await expect(page.locator('.control-message')).toContainText('Tenant new-corp was already registered. Nothing changed.');
  await expect(page.locator('.control-message').getByRole('link')).toHaveText('Open tenant');
});

test('a tenant named new opens its own page from the list', async ({ page }) => {
  const named = { ...tenantRows[0], tenantName: 'new', displayName: 'New Ventures' };
  await mockDashboard(page, { controls: true, tenants: [named] });
  await page.goto('/#/tenants');
  await page.getByRole('link', { name: 'new', exact: true }).click();
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('New Ventures');
  await expect(page.getByRole('region', { name: 'Current availability' })).toBeVisible();
});

// A details save after the operator's own suspend: refused when another operator saved first, saved when nobody did.
const adminEditors = [
  { entity: 'tenant', address: '/#/tenants/acme-industries', api: 'tenants/acme-industries', loaded: 2 },
  { entity: 'namespace', address: '/#/namespaces/billing?ns=billing', api: 'namespaces/billing', loaded: 1 }
] as const;
for (const editor of adminEditors) {
  for (const between of [0, 1]) {
    test(`a ${editor.entity}'s details saved after its suspend ${between ? 'meet a conflict when another operator saved first' : 'save when nobody else wrote'}`, async ({ page }) => {
      await mockDashboard(page, { controls: true, tenants: tenantRows });
      // The row's version on the server once another operator's save, if any, has landed.
      let version = editor.loaded + between;
      const sent: number[] = [];
      await page.route(new RegExp(`/api/v1/${editor.api}(/suspend)?(\\?|$)`), (route) => {
        const request = route.request();
        if (request.method() === 'GET') return route.fallback();
        if (request.url().includes('/suspend')) return route.fulfill({ json: { action: 'applied', version: ++version } });
        const expected = request.postDataJSON().expectedVersion;
        sent.push(expected);
        return expected === version
          ? route.fulfill({ json: { action: 'applied', version: ++version } })
          : route.fulfill({ status: 409, json: { action: 'version-conflict', version } });
      });
      await page.goto(editor.address);
      await expect(page.getByRole('region', { name: 'Current availability' })).toBeVisible();

      await page.locator('.detail-actions > summary').click();
      await page.getByRole('button', { name: `Suspend ${editor.entity}` }).click();
      await page.getByRole('dialog').getByRole('button', { name: `Suspend ${editor.entity}` }).click();
      await expect(page.getByText(`${editor.entity === 'tenant' ? 'Tenant' : 'Namespace'} suspended.`)).toBeVisible();
      // The menu's Suspend is gone and Resume stands beside the state: the menu closes over it, and focus is on the state.
      await expect(page.locator('.detail-actions')).not.toHaveAttribute('open');
      await expect(page.getByRole('region', { name: 'Current availability' })).toBeFocused();
      await expect(page.getByRole('button', { name: `Resume ${editor.entity}` })).toBeVisible();

      await page.getByText('Edit details').click();
      await page.getByLabel('Description').fill('Edited after the suspend.');
      await page.getByRole('button', { name: 'Save details' }).click();
      if (between) {
        await expect(page.getByText('Changed since you loaded it. Reload the current values before trying again.')).toBeVisible();
        await expect(page.getByRole('button', { name: 'Reload current values' })).toBeVisible();
        expect(sent).toEqual([editor.loaded]);
      } else {
        await expect(page.getByText('Details saved.')).toBeVisible();
        expect(sent).toEqual([editor.loaded + 1]);
      }
    });
  }
}

// Every detail page is built the same way, whatever it holds: the state of its subject behind a straight rule on the
// canvas, every section a row of one frame, and the related pages as chips under it.
// A state is toned where it judges its subject, plain where there is nothing yet to judge. A page is staged as the
// accessibility scan first stages its route, or as the named one of its states.
const framedPages: Array<[RouteName, { state: 'toned' | 'plain' | 'none'; related: boolean; staged?: string; closes?: false }]> = [
  ['job-detail', { state: 'toned', related: true }],
  ['definition-detail', { state: 'none', related: true }],
  ['calendar-detail', { state: 'toned', related: true }],
  ['calendar-detail', { state: 'toned', related: true, staged: 'a calendar with no current version' }],
  ['calendar-detail', { state: 'plain', related: true, staged: 'a new calendar', closes: false }],
  ['alert-detail', { state: 'toned', related: true }],
  ['schedule-detail', { state: 'toned', related: true }],
  ['worker-detail', { state: 'toned', related: true }],
  ['namespace-detail', { state: 'toned', related: true }],
  ['tenant-detail', { state: 'toned', related: true }],
  ['enqueue', { state: 'none', related: false, closes: false }],
  ['tenant-new', { state: 'none', related: false, closes: false }]
];
for (const [route, has] of framedPages) {
  test(`the ${route} page${has.staged ? ` (${has.staged})` : ''} is one frame of rows under its state, with its related pages as chips`, async ({ page }) => {
    await scanned.find(([name, state]) => name === route && (!has.staged || state === has.staged))![2](page);
    const frame = page.locator('.detail-main');
    await expect(frame).toHaveCount(1);
    const drawn = await frame.evaluate((frame) => {
      const clear = 'rgba(0, 0, 0, 0)';
      const box = frame.getBoundingClientRect();
      const edge = getComputedStyle(frame);
      const rows = [...frame.children].filter((row) => getComputedStyle(row).display !== 'none');
      const inside = frame.querySelectorAll('.focus-disclosure-body :is(.panel, .detail-panel, .focus-disclosure)');
      const facts = frame.querySelectorAll('.focus-disclosure-body .detail-readonly');
      return {
        edge: [edge.borderTopWidth, edge.borderLeftWidth, edge.borderTopLeftRadius !== '0px', edge.backgroundColor !== clear],
        // What a row floats, a card or a menu, is never cut at the frame's edge.
        clips: edge.overflowX !== 'visible' || edge.overflowY !== 'visible',
        rows: rows.length,
        // A row runs from one side of the frame to the other, under the row above it, ruled off and with no box of its own.
        loose: rows
          .map((row, index) => {
            const at = row.getBoundingClientRect();
            const style = getComputedStyle(row);
            const above = index ? rows[index - 1].getBoundingClientRect().bottom : box.top + 1;
            return (
              Math.abs(at.width - (box.width - 2)) < 0.5 && Math.abs(at.top - above) < 0.5 && style.borderTopWidth === (index ? '1px' : '0px') &&
              style.borderLeftWidth === '0px' && style.borderTopLeftRadius === '0px' && style.backgroundColor === clear
            );
          })
          .filter((sound) => !sound).length,
        // Nothing inside a row is a second frame.
        boxes: [...inside].filter((section) => getComputedStyle(section).borderLeftWidth !== '0px' || getComputedStyle(section).backgroundColor !== clear).length,
        // A list of facts takes its room from the row: none of its own over it, nor under it where it ends the row.
        padded: [...facts].filter((list) => getComputedStyle(list).marginTop !== '0px' || (list.matches(':last-child') && getComputedStyle(list).marginBottom !== '0px')).length
      };
    });
    expect(drawn.edge).toEqual(['1px', '1px', true, true]);
    expect(drawn.rows).toBeGreaterThan(0);
    expect(drawn).toMatchObject({ clips: false, loose: 0, boxes: 0, padded: 0 });
    // No section stands outside the frame.
    await expect(page.locator('.detail-workspace :is(.focus-disclosure, .detail-panel, .panel):not(.detail-main *)')).toHaveCount(0);
    // A definition's areas are rows like any other, its effective policy among them and open.
    if (route === 'definition-detail') {
      await expect(frame.locator(':scope > .focus-disclosure > summary .disclosure-title')).toHaveText(['Effective policy', 'Performance', 'Policy overrides', 'Tags', 'Change history', 'Metadata']);
      await expect(frame.locator(':scope > .focus-disclosure').first()).toHaveAttribute('open', '');
    }

    const state = page.locator('.focus-state');
    await expect(state).toHaveCount(has.state === 'none' ? 0 : 1);
    if (has.state !== 'none') {
      const rule = await state.evaluate((state) => {
        const style = getComputedStyle(state);
        return {
          rule: style.borderLeftWidth,
          others: [style.borderTopWidth, style.borderRightWidth, style.borderBottomWidth],
          straight: style.borderTopLeftRadius === '0px' && style.borderBottomLeftRadius === '0px',
          ground: style.backgroundColor,
          above: state.getBoundingClientRect().bottom <= document.querySelector('.detail-main')!.getBoundingClientRect().top,
          toned: style.getPropertyValue('--tone') !== ''
        };
      });
      expect(rule).toEqual({ rule: '2px', others: ['0px', '0px', '0px'], straight: true, ground: 'rgba(0, 0, 0, 0)', above: true, toned: has.state === 'toned' });
    }

    const chips = page.getByRole('navigation', { name: 'Related links' }).getByRole('link');
    if (has.related) {
      // The arrow is drawn after the name and is no part of it.
      for (const chip of await chips.all()) {
        const look = await chip.evaluate((chip) => ({
          name: chip.textContent!.trim(),
          outlined: getComputedStyle(chip).borderTopWidth,
          height: chip.getBoundingClientRect().height,
          arrow: getComputedStyle(chip, '::after').content
        }));
        expect(look.outlined, look.name).toBe('1px');
        expect(look.height, look.name).toBeGreaterThanOrEqual(24);
        expect(look.arrow, look.name).toContain('↗');
        await expect(page.getByRole('navigation', { name: 'Related links' }).getByRole('link', { name: look.name, exact: true })).toHaveCount(1);
      }
      expect(await chips.count()).toBeGreaterThan(0);
      expect(await chips.first().evaluate((chip) => chip.getBoundingClientRect().top >= document.querySelector('.detail-main')!.getBoundingClientRect().bottom)).toBe(true);
    } else {
      await expect(chips).toHaveCount(0);
    }

    // A row's summary shows its focus ring, and inside the row. A page of open sections alone has no row that closes.
    const summaries = frame.locator(':scope > .focus-disclosure > summary');
    if (has.closes === false) {
      await expect(summaries).toHaveCount(0);
    } else {
      const summary = summaries.last();
      await summary.focus();
      await page.keyboard.press('Shift+Tab');
      await page.keyboard.press('Tab');
      await expect(summary).toBeFocused();
      const ring = await summary.evaluate((summary) => {
        const style = getComputedStyle(summary);
        return { line: `${style.outlineStyle} ${style.outlineWidth}`, offset: style.outlineOffset, shows: style.outlineColor !== 'rgba(0, 0, 0, 0)' };
      });
      expect(ring).toEqual({ line: 'solid 2px', offset: '-2px', shows: true });
      // A row's hint follows its title; it does not stand at the far edge of a wide page.
      const hint = summary.locator('.disclosure-hint');
      if (await hint.count()) expect(await summary.evaluate((summary) => summary.querySelector('.disclosure-hint')!.getBoundingClientRect().left - summary.querySelector('.disclosure-title')!.getBoundingClientRect().right)).toBeLessThan(16);
    }
    // A phone scrolls the page no way but down.
    await page.setViewportSize({ width: 390, height: 844 });
    expect(await page.locator('main').evaluate((main) => main.scrollWidth - main.clientWidth)).toBe(0);
  });
}

// A host whose own ledger is eu and that reaches three more: apac quiet, sa refusing the sign-in, us not answering.
const fleet = [
  { ledgerName: 'eu', isHome: true },
  { ledgerName: 'apac', isHome: false },
  { ledgerName: 'sa', isHome: false },
  { ledgerName: 'us', isHome: false }
];
const openFleet = async (page: Page, options: Partial<Parameters<typeof mockDashboard>[1]> = {}, address = '/') => {
  await mockDashboard(page, {
    controls: true,
    ledgers: fleet,
    ledgerFaults: { us: 'unreachable', sa: 'unauthorized' },
    overviews: { apac: { failedCount: 0, readyCount: 40, executingCount: 3 } },
    ...options
  });
  await page.goto(address);
  await expect(page.locator('main h1')).toBeVisible();
};

test('a host that lists several ledgers opens on Global overview, trouble first and the quiet ledgers folded', async ({ page }) => {
  await openFleet(page);

  await expect(page).toHaveURL(/#\/global$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Global overview' })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Ledger' })).toHaveText('All ledgers');
  // No ledger is the picked one here, and a namespace belongs to one ledger.
  await expect(page.getByRole('button', { name: 'Ledger: All ledgers' })).toBeVisible();
  await expect(page.getByRole('button', { name: /^Namespace:/ })).toHaveCount(0);
  // Nor does the sidebar link to a ledger's screens: a row or the selector opens them, and names the ledger.
  await expect(page.locator('nav.side .side-scroll a')).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Acta: go to Global overview' })).toHaveAttribute('href', '#/global');
  const table = page.getByRole('table');
  // us did not answer; eu has a failed job; sa refused; apac is quiet and folded under the rest.
  await expect(table.getByRole('rowheader')).toHaveText([/^\s*us\s*$/, /^\s*eu\s*This host\s*$/, /^\s*sa\s*$/]);
  await expect(table.getByRole('row', { name: /^eu/ })).toContainText('Degraded');
  // Why it reads so is written under the row, as a link into that ledger, where a keyboard and a touch screen reach it.
  await expect(table.getByRole('link', { name: '1 failed job', exact: true })).toHaveAttribute('href', /^#\/jobs\?ledger=eu&status=failed$/);
  await expect(table.getByRole('row', { name: /^us/ })).toContainText('Unreachable It did not answer.');
  await expect(table.getByRole('row', { name: /^sa/ })).toContainText('No access It did not accept this sign-in.');
  // A ledger's fault is its own: the host is neither offline nor signed out.
  await expect(page.locator('.host-strip')).toHaveCount(0);
  // The totals are of the two that answered, and say which are left out.
  await expect(page.locator('.fleet-note')).toHaveText('The totals count 2 of 4 ledgers. Not counted: us, sa.');
  await expect(page.locator('.metric', { hasText: 'Ready' }).locator('.metric-value')).toHaveText('40');
  await expect(page.locator('.metric', { hasText: 'Executing' }).locator('.metric-value')).toHaveText('3 · up to 16 executors');
  // What needs a look in eu is under its row, and opens on eu.
  await expect(table.locator(`a[href="#/jobs/${jobRef}?ledger=eu"]`)).toBeVisible();
  await expect(table.getByRole('link', { name: 'All 1 failed jobs in eu' })).toHaveAttribute('href', '#/jobs?ledger=eu&status=failed');

  const fold = table.getByRole('button', { name: /1 quiet ledger/ });
  await expect(fold).toHaveAttribute('aria-expanded', 'false');
  await fold.click();
  const quiet = table.getByRole('row', { name: /^apac/ });
  await expect(quiet).toContainText('Quiet');
  await expect(quiet.getByRole('link', { name: '40' })).toHaveAttribute('href', '#/jobs?ledger=apac&status=ready');
});

test('on a phone each ledger of Global overview is a card that names its figures, and nothing scrolls sideways', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await openFleet(page);
  const table = page.getByRole('table');
  expect(await table.evaluate((table) => table.parentElement!.scrollWidth <= table.parentElement!.clientWidth)).toBe(true);
  // The column headings are off the screen, so each figure carries its column's name, and the fault's sentence is whole.
  const failed = table.getByRole('row', { name: /^eu/ }).locator('td[data-label="Failed"]');
  expect(await failed.evaluate((cell) => getComputedStyle(cell, '::before').content)).toBe('"Failed"');
  const sentence = table.getByRole('row', { name: /^us/ }).getByText('It did not answer.');
  const box = (await sentence.boundingBox())!;
  expect(box.x + box.width).toBeLessThanOrEqual(390);
});

test("a ledger's name heads its row as a cell of it: it scrolls with the row and takes the row's tint", async ({ page }) => {
  await openFleet(page);
  const table = page.getByRole('table');
  const fill = (cell: Locator) => cell.evaluate((cell) => getComputedStyle(cell).backgroundColor);
  // us did not answer, so its row is tinted; sa refused the sign-in, and its row is not.
  for (const name of ['us', 'sa']) {
    const row = table.getByRole('row', { name: new RegExp(`^${name}`) });
    const header = row.getByRole('rowheader');
    const cell = row.getByRole('cell').first();
    expect(await header.evaluate((header) => getComputedStyle(header).position)).toBe('static');
    expect(await fill(header), name).toBe(await fill(cell));
    await row.hover();
    expect(await fill(header), `${name} under the pointer`).not.toBe('rgba(0, 0, 0, 0)');
    expect(await fill(header), `${name} under the pointer`).toBe(await fill(cell));
  }
});

test("Global overview's cards show their second figures and keep their values on one line, and its counts stand right", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  // Seven digits: a note after them wraps under them at this width.
  await openFleet(page, { overviews: { apac: { failedCount: 0, unresolvedAlertCount: 1234567, deadWorkerCount: 1234567, staleWorkerCount: 3 } } });
  await expect(page.locator('.metric', { hasText: 'Unresolved alerts' }).locator('.metric-value')).toHaveText('1234567 · 0 critical');
  await expect(page.locator('.metric', { hasText: 'Dead workers' }).locator('.metric-value')).toHaveText('1234567 · 3 stale');
  const tops = await page.locator('.metric-value').evaluateAll((values) =>
    values.map((value) => {
      const range = document.createRange();
      range.selectNodeContents(value.firstChild!);
      return Math.round(range.getClientRects()[0].top);
    })
  );
  expect(new Set(tops).size, tops.join(' ')).toBe(1);
  const table = page.getByRole('table');
  for (const cell of [table.getByRole('columnheader', { name: 'Executing' }), table.getByRole('row', { name: /^eu/ }).getByRole('cell').nth(2)]) {
    expect(await cell.evaluate((cell) => getComputedStyle(cell).textAlign)).toBe('right');
  }
});

test('quick search on Global overview offers the ledgers, asks none of them, and opens the one picked', async ({ page }) => {
  const asked: string[] = [];
  await openFleet(page);
  page.on('request', (request) => {
    if (/\/api\/v1\/(definitions|namespaces|tenants)\?/.test(request.url())) asked.push(request.url());
  });

  await page.keyboard.press('Control+k');
  const input = page.getByRole('combobox', { name: 'Quick search' });
  const options = page.getByRole('option');
  // No page of a ledger the screen does not show, and the ledgers themselves.
  await expect(options).toHaveText([/eu open its overview/, /apac/, /sa/, /us/]);
  await expect(page.getByRole('button', { name: 'ns:' })).toHaveCount(0);

  await input.fill('corr:order-1');
  await expect(options).toHaveText([/Open a ledger first: this search runs inside one/]);
  await input.fill(jobRef);
  await expect(options).toHaveText([/on eu/]);

  await input.fill('ap');
  await expect(options).toHaveText([/apac/]);
  // Past the palette's wait before it asks: on a ledger's page this text would have asked three lists by now.
  await page.waitForTimeout(400);
  expect(asked).toEqual([]);
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/#\/\?ledger=apac$/);
  await expect(page.locator('main h1')).toHaveText('Overview');

  // On a ledger's own page the palette lists the way back beside that ledger's pages, and finds another ledger.
  await page.keyboard.press('Control+k');
  await input.fill('glob');
  await expect(options.first()).toHaveText(/Global overview/);
  await input.fill('eu');
  await expect(page.getByRole('option', { name: /^eu/ })).toBeVisible();
});

test('the ledger list opens with all ledgers, then the one in trouble, and asks none that Global overview has heard from', async ({ page }) => {
  const calls: string[] = [];
  await openFleet(page);
  await expect(page.getByRole('table').getByRole('row', { name: /^us/ })).toContainText('Unreachable');
  page.on('request', (request) => {
    if (request.url().includes('/api/v1/')) calls.push(request.url());
  });

  await page.getByRole('button', { name: 'Ledger: All ledgers' }).click();
  const list = page.getByRole('listbox');
  // us did not answer, so it is first under its own heading; the rest keep the host's order.
  await expect(list.getByRole('option')).toHaveText([/All ledgers/, /us\s*Unreachable/, /eu\s*This host\s*mock/, /apac\s*mock/, /sa\s*No access/]);
  await expect(list.locator('.group')).toHaveText(['Needs attention', 'Ledgers']);
  await expect(list.getByRole('option', { name: /All ledgers/ })).toHaveAttribute('aria-selected', 'true');
  expect(calls.filter((url) => url.includes('/capabilities'))).toEqual([]);
});

test('opening a ledger loads the page on it, and every call after names it', async ({ page }) => {
  const calls: string[] = [];
  await openFleet(page, { onLedger: (asked, path) => calls.push(`${asked ?? '-'} ${path}`) });
  await page.getByRole('table').getByRole('button', { name: /quiet ledger/ }).click();
  // The calls counted are the new page's: the count starts over when its document is asked for.
  page.on('request', (request) => {
    if (request.isNavigationRequest()) calls.length = 0;
  });

  // The page is loaded again: nothing the last one held, a cached answer or a form, comes along. The list of ledgers
  // alone does, for the new page's first frame, and that page reads it again.
  await Promise.all([page.waitForEvent('load'), page.getByRole('table').getByRole('link', { name: 'apac' }).click()]);
  await expect(page.getByRole('heading', { level: 1, name: 'Overview' })).toBeVisible();
  await expect(page).toHaveURL(/#\/\?ledger=apac$/);
  // The list and the host's own capabilities name no ledger, and everything else names apac.
  await expect.poll(() => [...new Set(calls.filter((call) => call.startsWith('- ')))].sort()).toEqual(['- capabilities', '- ledgers']);
  expect([...new Set(calls.map((call) => call.split(' ')[0]))].sort()).toEqual(['-', 'apac']);
  // The context row says where the page is, and every link of the shell stays on that ledger.
  await expect(page.getByRole('navigation', { name: 'Ledger' })).toContainText('apac');
  await expect(page.getByRole('link', { name: 'All ledgers' })).toHaveAttribute('href', '#/global');
  await expect(page.getByRole('link', { name: 'Jobs', exact: true })).toHaveAttribute('href', '#/jobs?ledger=apac');
  // Every link of a screen stays on it too.
  await page.getByRole('link', { name: 'Jobs', exact: true }).click();
  await expect(page.locator(`a[href^="#/jobs/${jobRef}?ledger=apac"]`).first()).toBeVisible();

  // A detail's link back to its list stays on the ledger too, on a page loaded at the detail's own address.
  await page.goto(`/#/jobs/${jobRef}@apac?ledger=apac`);
  await page.reload();
  await expect(page.getByRole('navigation', { name: 'Breadcrumb' }).getByRole('link')).toHaveAttribute('href', '#/jobs?ledger=apac');
  await page.goBack();
  // The list of ledgers moves the page to another, onto the list this screen belongs to.
  await page.getByRole('button', { name: 'Ledger: apac' }).click();
  await expect(page.getByRole('option', { name: /^us/ })).toContainText('Unreachable');
  await expect(page.getByRole('option', { name: /^eu/ })).toContainText('This host');
  await page.getByRole('option', { name: /^eu/ }).click();
  await expect(page).toHaveURL(/#\/jobs\?ledger=eu$/);
  await expect(page.locator(`a[href^="#/jobs/${jobRef}?ledger=eu"]`).first()).toBeVisible();
});

test('Global overview writes the description of a ledger on one line under its row, whole on a phone', async ({ page }) => {
  const told = 'Orders and billing for EU customers. Frankfurt. '.repeat(8).trim();
  await page.setViewportSize({ width: 900, height: 800 });
  await openFleet(page, { ledgerDescriptions: { eu: told, apac: 'Singapore.' } });
  const table = page.getByRole('table');
  const line = table.locator('.fleet-description');
  // eu's stands over its reasons; apac's is under its row inside the fold; us and sa, which did not answer, have none.
  await expect(line).toHaveCount(1);
  await expect(line).toHaveText(told);
  await expect(line).toHaveAttribute('title', told);
  expect(await table.getByRole('row', { name: /^eu/ }).evaluate((row) => row.nextElementSibling!.querySelector('.fleet-description + .fleet-reasons') !== null)).toBe(true);
  // A long one is cut, on one line, and widens neither the table nor the page.
  const cut = await line.evaluate((p) => ({ cut: p.scrollWidth > p.clientWidth, lines: Math.round(p.getBoundingClientRect().height / parseFloat(getComputedStyle(p).lineHeight)) }));
  expect(cut).toEqual({ cut: true, lines: 1 });
  expect(await page.locator('main').evaluate((main) => main.scrollWidth - main.clientWidth)).toBe(0);
  // The header cell names the ledger and nothing more: a reader of the row's cells does not hear the description with each.
  await expect(table.getByRole('rowheader', { name: /^eu/ })).not.toContainText('Orders');
  await table.getByRole('button', { name: /1 quiet ledger/ }).click();
  await expect(line).toHaveText([told, 'Singapore.']);

  await page.setViewportSize({ width: 390, height: 844 });
  expect(await line.first().evaluate((p) => p.scrollWidth <= p.clientWidth && p.getBoundingClientRect().height > 2 * parseFloat(getComputedStyle(p).lineHeight))).toBe(true);
  expect(await page.locator('main').evaluate((main) => main.scrollWidth - main.clientWidth)).toBe(0);
});

test('the selector says it is asking while the ledger of the page has not answered', async ({ page }) => {
  await openFleet(page, {}, '/#/jobs?ledger=eu');
  // From here apac answers who it is only when it is let go.
  let letGo = () => {};
  const held = new Promise<void>((resolve) => (letGo = resolve));
  await page.route('**/api/v1/capabilities*', async (route) => {
    if (route.request().headers()['x-acta-ledger'] === 'apac') await held;
    await route.fallback();
  });

  await page.getByRole('button', { name: 'Ledger: eu' }).click();
  await page.getByRole('option', { name: /^apac/ }).click();
  const second = page.locator('.ledger-selector .face-sub');
  await expect(second).toHaveText('Asking…');
  // The word waits a moment before it shows, and then it shows.
  await expect(second).toBeVisible();
  letGo();
  await expect(second).toHaveText('mock');
  await expect(second).not.toHaveClass(/asking/);
});

test('a ledger with a display name shows it beside its name, in the selector and in the context row', async ({ page }) => {
  await openFleet(page, { ledgerDisplayNames: { apac: 'Asia Pacific' } }, '/#/jobs?ledger=apac');
  const selector = page.locator('.ledger-selector');
  await expect(selector.locator('.face-name')).toHaveText('Asia Pacific');
  await expect(selector.locator('.face-sub')).toHaveText('apac');
  // The two are two words: read aloud or copied, the row is not 'Asia Pacificapac'.
  await expect(page.getByRole('navigation', { name: 'Ledger' }).locator('.ctx-ledger-name')).toHaveText('Asia Pacific apac', { useInnerText: true });
});

test('a page loaded on another ledger draws its sidebar before the host has listed its ledgers again', async ({ page }) => {
  await openFleet(page, {}, '/#/jobs?ledger=eu');
  // From here the host's list of ledgers answers only when it is let go.
  let letGo = () => {};
  let held = new Promise<void>((resolve) => (letGo = resolve));
  let asked = 0;
  await page.route('**/api/v1/ledgers?*', async (route) => {
    asked++;
    await held;
    await route.fallback();
  });

  await page.getByRole('button', { name: 'Ledger: eu' }).click();
  await page.getByRole('option', { name: /^apac/ }).click();
  // The new page starts from the list the one before it held: its sidebar and its rows are there while it waits.
  await expect(page.getByRole('button', { name: 'Ledger: apac' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Jobs', exact: true })).toHaveAttribute('href', '#/jobs?ledger=apac');
  await expect(page.locator(`a[href^="#/jobs/${jobRef}?ledger=apac"]`).first()).toBeVisible();
  // It reads the list again all the same.
  expect(asked).toBe(1);
  // The list arriving while the page shows Global overview leaves the page on apac: its Jobs open with no new load.
  await page.getByRole('link', { name: 'Acta: go to Global overview' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Global overview' })).toBeVisible();
  const answered = page.waitForResponse((response) => response.url().includes('/api/v1/ledgers'));
  letGo();
  await answered;
  await page.evaluate(() => new Promise(requestAnimationFrame));
  await page.goto('/#/jobs?ledger=apac');
  await expect(page.locator(`a[href^="#/jobs/${jobRef}?ledger=apac"]`).first()).toBeVisible();
  expect(asked).toBe(1);

  // A plain reload keeps nothing: that page waits for the host's list.
  held = new Promise<void>((resolve) => (letGo = resolve));
  await page.reload();
  await expect(page.locator('nav.side .brand')).toBeVisible();
  await expect(page.locator('nav.side .side-scroll a')).toHaveCount(0);
  letGo();
  await expect(page.getByRole('button', { name: 'Ledger: apac' })).toBeVisible();
});

test("a ledger that refuses the sign-in, or does not answer, says so on its own screens and ends no session", async ({ page }) => {
  await openFleet(page, {}, '/#/jobs?ledger=sa');

  await expect(page.getByRole('alert').first()).toContainText("Ledger 'sa' did not accept this sign-in.");
  await expect(page.locator('.host-strip')).toHaveCount(0);

  await page.goto('/#/jobs?ledger=us');
  await expect(page.getByRole('alert').first()).toContainText("Ledger 'us' did not answer.");
  await expect(page.locator('.host-strip')).toHaveCount(0);
  // The host still answers: its own ledger is one pick away.
  await page.getByRole('button', { name: 'Ledger: us' }).click();
  await page.getByRole('option', { name: /^eu/ }).click();
  await expect(page.locator(`a[href^="#/jobs/${jobRef}?ledger=eu"]`).first()).toBeVisible();
});

test('an address that names no ledger of the host opens Global overview, and one ledger alone has none of it', async ({ page }) => {
  await openFleet(page, {}, '/#/jobs?ledger=zz');
  await expect(page).toHaveURL(/#\/global$/);
  await page.goto('/#/jobs');
  await expect(page).toHaveURL(/#\/global$/);
  // A ref addressed to another ledger of the list opens on that ledger from wherever it is typed.
  await page.goto(`/#/jobs/${jobRef}@apac?ledger=apac`);
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  // A link written outside the dashboard carries the ledger in its ref alone, and opens on that ledger too.
  await page.goto('/#/jobs?ledger=eu');
  await page.goto(`/#/jobs/${jobRef}@apac`);
  await expect(page).toHaveURL(new RegExp(`#/jobs/${jobRef}@apac[?]ledger=apac$`));
  await expect(page.getByRole('region', { name: 'Job status' })).toBeVisible();
  await page.goto(`/#/jobs/${jobRef}@zz`);
  await expect(page).toHaveURL(/#\/global$/);
  await page.unrouteAll();

  // One ledger: no list of ledgers, no crumb, no name in any address, and the brand opens its Overview.
  await mockDashboard(page, { controls: true });
  await page.goto('about:blank');
  await page.goto('/#/global');
  await expect(page).toHaveURL(/#\/$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Overview' })).toBeVisible();
  await expect(page.getByRole('navigation', { name: 'Ledger' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: /^Ledger:/ })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Acta: go to Overview' })).toHaveAttribute('href', '#/');
  await expect(page.getByRole('link', { name: 'Jobs', exact: true })).toHaveAttribute('href', '#/jobs');
  await page.goto('/#/global/');
  await expect(page.getByRole('heading', { level: 1, name: 'Overview' })).toBeVisible();
  // An address kept from a sign-in that listed more loses the ledger's own name: the page is on it already.
  await page.goto('/#/jobs?ledger=eu&status=failed');
  await expect(page).toHaveURL(/#\/jobs\?status=failed$/);
  await expect(page.locator(`a[href^="#/jobs/${jobRef}"]`).first()).toBeVisible();
  // One that names another ledger is never answered with this one's rows: the page says so and asks nothing.
  const asked: string[] = [];
  page.on('request', (request) => { if (request.url().includes('/api/v1/jobs')) asked.push(request.url()); });
  await page.goto('/#/jobs?ledger=us&status=failed');
  await expect(page.locator('main .state')).toHaveText("This sign-in reads no ledger named 'us' on this host. Open Overview");
  expect(asked).toEqual([]);
  await page.getByRole('link', { name: 'Open Overview' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Overview' })).toBeVisible();
});

test('a sign-in that reads no ledger of the host is told so, and nothing is asked of a ledger', async ({ page }) => {
  const sent: string[] = [];
  await mockDashboard(page, { controls: true, ledgers: [], onRequest: (path) => sent.push(path) });
  await page.goto('/#/jobs');

  await expect(page.locator('main .state')).toHaveText('This sign-in reads no ledger on this host.');
  await expect(page.getByRole('button', { name: /^Namespace:/ })).toHaveCount(0);
  expect([...new Set(sent)].sort()).toEqual(['capabilities', 'ledgers']);
});

test('every screen has an accessibility scan', () => {
  const screens = Object.values(routeMetadata).filter((route) => !route.navQuery).map((route) => route.name);
  expect(screens.filter((name) => !scanned.some(([route]) => route === name))).toEqual([]);
});

for (const [, state, stage, settings] of scanned) {
  for (const theme of THEMES) {
    test(`${state} passes the accessibility scan in the ${theme} theme`, async ({ page }) => {
      await page.addInitScript(
        (stored) => localStorage.setItem('acta-appearance-v2', JSON.stringify(stored)),
        { themeId: theme, ...settings }
      );
      await stage(page);
      await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
      expect(await violations(page)).toEqual([]);
    });
  }
}

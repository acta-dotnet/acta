import { linkLedger, pageLedger } from './ledger.ts';

export type RouteName =
  | 'global'
  | 'overview'
  | 'jobs'
  | 'jobs-permanent'
  | 'jobs-history'
  | 'job-detail'
  | 'enqueue'
  | 'events'
  | 'definitions'
  | 'definition-detail'
  | 'schedules'
  | 'schedule-detail'
  | 'calendars'
  | 'calendar-detail'
  | 'workers'
  | 'worker-detail'
  | 'alerts'
  | 'alert-detail'
  | 'namespaces'
  | 'namespace-detail'
  | 'tenants'
  | 'tenant-detail'
  | 'tenant-new'
  | 'not-found';

export type NavigationSection = 'Operate' | 'Configure' | 'Admin';

export interface RouteMetadata {
  name: RouteName;
  label: string;
  section: NavigationSection | null;
  fullHeight: boolean;
  activeNav: RouteName | null;
  navPath?: string;
  navOrder?: number;
  icon?: string;
  /** Extra hash-query params baked into the nav link: filtered aliases of another route's screen. */
  navQuery?: Record<string, string>;
}

const routeRegistry: RouteMetadata[] = [
  { name: 'global', label: 'Global overview', section: null, fullHeight: false, activeNav: null },
  { name: 'overview', label: 'Overview', section: 'Operate', fullHeight: false, activeNav: 'overview', navPath: '', navOrder: 0, icon: 'dashboard' },
  { name: 'jobs', label: 'Jobs', section: 'Operate', fullHeight: true, activeNav: 'jobs', navPath: 'jobs', navOrder: 1, icon: 'cube' },
  // Filtered aliases of the jobs screen: same route, a baked-in view filter.
  { name: 'jobs-history', label: 'Job history', section: 'Operate', fullHeight: true, activeNav: 'jobs-history', navPath: 'jobs', navOrder: 2, icon: 'counter-clockwise-clock', navQuery: { view: 'history' } },
  { name: 'jobs-permanent', label: 'Permanent jobs', section: 'Operate', fullHeight: true, activeNav: 'jobs-permanent', navPath: 'jobs', navOrder: 3, icon: 'reload', navQuery: { view: 'permanent' } },
  { name: 'job-detail', label: 'Job', section: 'Operate', fullHeight: false, activeNav: 'jobs' },
  { name: 'enqueue', label: 'Enqueue job', section: 'Operate', fullHeight: false, activeNav: 'jobs' },
  { name: 'alerts', label: 'Alerts', section: 'Operate', fullHeight: true, activeNav: 'alerts', navPath: 'alerts', navOrder: 4, icon: 'bell' },
  { name: 'alert-detail', label: 'Alert', section: 'Operate', fullHeight: false, activeNav: 'alerts' },
  { name: 'workers', label: 'Workers', section: 'Operate', fullHeight: true, activeNav: 'workers', navPath: 'workers', navOrder: 5, icon: 'desktop' },
  { name: 'worker-detail', label: 'Worker', section: 'Operate', fullHeight: false, activeNav: 'workers' },
  { name: 'events', label: 'Events', section: 'Operate', fullHeight: true, activeNav: 'events', navPath: 'events', navOrder: 6, icon: 'activity-log' },
  // Schedules are cadences (a clock); the calendar catalog is days and hours (a calendar).
  { name: 'schedules', label: 'Schedules', section: 'Configure', fullHeight: true, activeNav: 'schedules', navPath: 'schedules', navOrder: 0, icon: 'clock' },
  { name: 'schedule-detail', label: 'Schedule', section: 'Configure', fullHeight: false, activeNav: 'schedules' },
  { name: 'definitions', label: 'Definitions', section: 'Configure', fullHeight: true, activeNav: 'definitions', navPath: 'definitions', navOrder: 1, icon: 'reader' },
  { name: 'definition-detail', label: 'Definition', section: 'Configure', fullHeight: false, activeNav: 'definitions' },
  { name: 'calendars', label: 'Calendars', section: 'Configure', fullHeight: true, activeNav: 'calendars', navPath: 'calendars', navOrder: 2, icon: 'calendar' },
  { name: 'calendar-detail', label: 'Calendar', section: 'Configure', fullHeight: false, activeNav: 'calendars' },
  { name: 'namespaces', label: 'Namespaces', section: 'Admin', fullHeight: true, activeNav: 'namespaces', navPath: 'namespaces', navOrder: 0, icon: 'layers' },
  { name: 'namespace-detail', label: 'Namespace', section: 'Admin', fullHeight: false, activeNav: 'namespaces' },
  { name: 'tenants', label: 'Tenants', section: 'Admin', fullHeight: true, activeNav: 'tenants', navPath: 'tenants', navOrder: 1, icon: 'person' },
  { name: 'tenant-detail', label: 'Tenant', section: 'Admin', fullHeight: false, activeNav: 'tenants' },
  { name: 'tenant-new', label: 'Register tenant', section: 'Admin', fullHeight: false, activeNav: 'tenants' },
  { name: 'not-found', label: 'Not found', section: null, fullHeight: false, activeNav: null }
];

export const routeMetadata = Object.fromEntries(routeRegistry.map((route) => [route.name, route])) as Record<RouteName, RouteMetadata>;

export const navigationGroups = (['Operate', 'Configure', 'Admin'] as const).map((label) => ({
  label,
  routes: routeRegistry
    .filter((route) => route.section === label && route.navPath !== undefined)
    .sort((a, b) => (a.navOrder ?? 0) - (b.navOrder ?? 0))
}));

export function navigationHref(route: RouteMetadata, namespace?: string | null): string {
  return href(route.navPath ?? '', { ...route.navQuery, ns: ns(namespace) });
}

type QueryValue = string | number | boolean | null | undefined;

// Every address of a ledger's screen is built here, so the ledger's name joins each one in one place: the page's, or
// the one the ref of a job, a worker or an alert is addressed to.
function href(path: string, query: Record<string, QueryValue> = {}, ref?: string): string {
  const ledger = linkLedger(ref);
  // A namespace belongs to one ledger, so a link to another ledger carries none.
  const away = ledger !== undefined && ledger !== pageLedger();
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ledger, ...query, ...(away ? { ns: undefined } : {}) })) {
    if (value !== undefined && value !== null && value !== '') params.set(key, String(value));
  }
  const encoded = params.toString();
  return '#/' + path + (encoded ? `?${encoded}` : '');
}

const ns = (namespace?: string | null) => namespace || undefined;

// A ref's path segment, where an address's `@` stays literal: a fragment may carry it, and the router reads both forms.
const refSegment = (ref: string) => encodeURIComponent(ref).replaceAll('%40', '@');

/** The same address on another ledger of the host's list. */
export function onLedger(address: string, ledger: string): string {
  // The query starts at the first `?`, as the router reads it: an address written by hand may hold another.
  const at = address.indexOf('?');
  const path = at < 0 ? address : address.slice(0, at);
  const params = new URLSearchParams(at < 0 ? '' : address.slice(at + 1));
  params.delete('ledger');
  const rest = params.toString();
  return path + '?ledger=' + encodeURIComponent(ledger) + (rest ? '&' + rest : '');
}

export const routes = {
  // Every ledger the host lists; it belongs to none, so it carries no ledger's name.
  global: () => '#/global',
  overview: (options: { namespace?: string | null } = {}) => href('', { ns: ns(options.namespace) }),
  jobs: (options: { namespace?: string | null; status?: string | null; jobName?: string | null; correlationKey?: string | null; tenantName?: string | null; lane?: string | null } = {}) =>
    href('jobs', { ns: ns(options.namespace), status: options.status, jobName: options.jobName, correlationKey: options.correlationKey, tenantName: options.tenantName, lane: options.lane }),
  job: (jobRef: string, options: { namespace?: string | null } = {}) =>
    href(`jobs/${refSegment(jobRef)}`, { ns: ns(options.namespace) }, jobRef),
  enqueue: (options: { namespace?: string | null; jobName?: string | null; from?: string | null } = {}) =>
    href('enqueue', { ns: ns(options.namespace), jobName: options.jobName, from: options.from }),
  events: (options: { namespace?: string | null; tenantName?: string | null; jobRef?: string | null } = {}) =>
    href('events', { ns: ns(options.namespace), tenantName: options.tenantName, jobRef: options.jobRef }),
  workers: (options: { namespace?: string | null; status?: string | null } = {}) => href('workers', { ns: ns(options.namespace), status: options.status }),
  worker: (workerRef: string, options: { namespace?: string | null } = {}) =>
    href(`workers/${refSegment(workerRef)}`, { ns: ns(options.namespace) }, workerRef),
  alerts: (options: { namespace?: string | null } = {}) => href('alerts', { ns: ns(options.namespace) }),
  alert: (alertRef: string, options: { namespace?: string | null } = {}) =>
    href(`alerts/${refSegment(alertRef)}`, { ns: ns(options.namespace) }, alertRef),
  definitions: (options: { namespace?: string | null } = {}) => href('definitions', { ns: ns(options.namespace) }),
  definition: (jobNamespace: string, jobName: string, options: { namespace?: string | null } = {}) =>
    href(`definitions/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(jobName)}`, { ns: ns(options.namespace ?? jobNamespace) }),
  schedules: (options: { namespace?: string | null } = {}) => href('schedules', { ns: ns(options.namespace) }),
  schedule: (namespace: string, jobName: string, scheduleName: string) => href(`schedules/${encodeURIComponent(namespace)}/${encodeURIComponent(jobName)}/${encodeURIComponent(scheduleName)}`, { ns: namespace }),
  calendars: (options: { namespace?: string | null; role?: string | null; nameContains?: string | null } = {}) =>
    href('calendars', { ns: ns(options.namespace), role: options.role, q: options.nameContains }),
  // A family is addressed by its natural key; `version` shows one version, `role` opens the editor for a family that does not exist yet.
  calendar: (jobNamespace: string, calendarName: string, options: { namespace?: string | null; version?: number | null; role?: string | null } = {}) =>
    href(`calendars/${encodeURIComponent(jobNamespace)}/${encodeURIComponent(calendarName)}`, { ns: ns(options.namespace), v: options.version, role: options.role }),
  namespaces: (options: { namespace?: string | null } = {}) => href('namespaces', { ns: ns(options.namespace) }),
  namespace: (name: string, options: { namespace?: string | null } = {}) => href(`namespaces/${encodeURIComponent(name)}`, { ns: ns(options.namespace) }),
  tenants: (options: { namespace?: string | null } = {}) => href('tenants', { ns: ns(options.namespace) }),
  tenant: (tenantName: string, options: { namespace?: string | null } = {}) => href(`tenants/${encodeURIComponent(tenantName)}`, { ns: ns(options.namespace) }),
  // Registration stands outside tenants/, where every segment is a tenant's name, `new` included.
  newTenant: (options: { namespace?: string | null } = {}) => href('register-tenant', { ns: ns(options.namespace) })
};

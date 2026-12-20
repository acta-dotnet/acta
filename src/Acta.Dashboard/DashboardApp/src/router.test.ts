import assert from 'node:assert/strict';
import test from 'node:test';
import { parseRouteHash } from './router.ts';
import { onLedger, routes } from './routes.ts';
import { linkLedger, openLedgers, pageLedger } from './ledger.ts';

const WORKER_REF = 'wrk_01a00839ac007d0897f301df388fb723';
const ALERT_REF = 'alr_01a0083ad2c8768f88152ef8864d3a8c';

test('worker detail route parses a worker ref', () => {
  assert.deepEqual(parseRouteHash(`#/workers/${WORKER_REF}?ns=billing`), { name: 'worker-detail', workerRef: WORKER_REF });
});

test('alert detail route parses an alert ref', () => {
  assert.deepEqual(parseRouteHash(`#/alerts/${ALERT_REF}`), { name: 'alert-detail', alertRef: ALERT_REF });
});

test('definition detail route parses the namespace and name pair', () => {
  assert.deepEqual(parseRouteHash('#/definitions/billing/send-invoice'), {
    name: 'definition-detail',
    defNamespace: 'billing',
    defName: 'send-invoice'
  });
});

test('calendar detail route parses the namespace and name pair, the version staying in the query', () => {
  assert.deepEqual(parseRouteHash('#/calendars/sys/office-hours?ns=billing&v=3'), {
    name: 'calendar-detail',
    calendarNamespace: 'sys',
    calendarName: 'office-hours'
  });
  assert.deepEqual(parseRouteHash('#/calendars'), { name: 'calendars' });
  assert.deepEqual(parseRouteHash('#/calendars/sys'), { name: 'not-found' });
});

test('calendar links keep the scope and carry the version or the new family role', () => {
  assert.equal(routes.calendar('sys', 'office-hours', { namespace: 'billing', version: 3 }), '#/calendars/sys/office-hours?ns=billing&v=3');
  assert.equal(routes.calendar('billing', 'pay-days', { role: 'occurrence' }), '#/calendars/billing/pay-days?role=occurrence');
  assert.equal(routes.calendars({ namespace: 'billing' }), '#/calendars?ns=billing');
});

test('a tenant named new opens its page, and registration has an address no tenant name can take', () => {
  assert.deepEqual(parseRouteHash('#/tenants/new'), { name: 'tenant-detail', tenantName: 'new' });
  assert.equal(routes.tenant('new'), '#/tenants/new');
  assert.equal(routes.newTenant({ namespace: 'billing' }), '#/register-tenant?ns=billing');
  assert.deepEqual(parseRouteHash(routes.newTenant({ namespace: 'billing' })), { name: 'tenant-new' });
  assert.deepEqual(parseRouteHash('#/register-tenant/acme'), { name: 'not-found' });
});

test('over-long and unknown routes resolve to not found', () => {
  assert.deepEqual(parseRouteHash('#/workers/a/b'), { name: 'not-found' });
  assert.deepEqual(parseRouteHash('#/definitions/billing'), { name: 'not-found' });
  assert.deepEqual(parseRouteHash('#/does-not-exist'), { name: 'not-found' });
});

test('a link to an address keeps its @, and the literal and the encoded form open the same page', () => {
  const job = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu';
  assert.equal(routes.job(job, { namespace: 'billing' }), `#/jobs/${job}?ns=billing`);
  assert.equal(routes.worker(WORKER_REF + '@eu'), `#/workers/${WORKER_REF}@eu`);
  assert.equal(routes.alert(ALERT_REF + '@eu'), `#/alerts/${ALERT_REF}@eu`);
  for (const hash of [routes.job(job), '#/jobs/job_0195c3e8a4f17d2e9b6a51c072c9e1a4%40eu']) {
    assert.deepEqual(parseRouteHash(hash), { name: 'job-detail', jobRef: job });
  }
  assert.deepEqual(parseRouteHash(`#/workers/${WORKER_REF}%40eu`), { name: 'worker-detail', workerRef: WORKER_REF + '@eu' });
  assert.deepEqual(parseRouteHash(`#/alerts/${ALERT_REF}@eu`), { name: 'alert-detail', alertRef: ALERT_REF + '@eu' });
});

test('worker links preserve namespace scope', () => {
  assert.equal(routes.worker(WORKER_REF, { namespace: 'billing' }), `#/workers/${WORKER_REF}?ns=billing`);
});

test('definition links carry the natural key and default their scope to the namespace', () => {
  assert.equal(routes.definition('billing', 'send-invoice'), '#/definitions/billing/send-invoice?ns=billing');
});

// Last in the file: the page's ledger is module state, and this test leaves it as it found it.
test('on a host that lists several ledgers every address names one, and an addressed ref names its own', () => {
  const fleet = [
    { ledgerName: 'eu', isHome: true },
    { ledgerName: 'us', isHome: false }
  ];
  try {
    // One ledger, named or not: no address carries a name, and a named one is still what every request names.
    openLedgers([{ ledgerName: 'eu', isHome: true }], null);
    assert.equal(pageLedger(), 'eu');
    assert.equal(routes.jobs({ status: 'failed' }), '#/jobs?status=failed');
    assert.equal(linkLedger('job_0195c3e8a4f17d2e9b6a51c072c9e1a4@us'), undefined);

    // The address's ledger where the host lists it, else the first listed: the host's own.
    openLedgers(fleet, 'us');
    assert.equal(pageLedger(), 'us');
    openLedgers(fleet, 'zz');
    assert.equal(pageLedger(), 'eu');

    assert.equal(routes.jobs({ namespace: 'shop', status: 'failed' }), '#/jobs?ledger=eu&ns=shop&status=failed');
    assert.equal(routes.overview(), '#/?ledger=eu');
    assert.equal(routes.global(), '#/global');
    assert.equal(routes.job('job_0195c3e8a4f17d2e9b6a51c072c9e1a4@us'), '#/jobs/job_0195c3e8a4f17d2e9b6a51c072c9e1a4@us?ledger=us');
    assert.equal(routes.job('job_0195c3e8a4f17d2e9b6a51c072c9e1a4'), '#/jobs/job_0195c3e8a4f17d2e9b6a51c072c9e1a4?ledger=eu');
    // A namespace is one ledger's: it stays on a link within the page's ledger and is left off a link to another.
    assert.equal(routes.job('job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu', { namespace: 'shop' }), '#/jobs/job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu?ledger=eu&ns=shop');
    assert.equal(routes.job('job_0195c3e8a4f17d2e9b6a51c072c9e1a4@us', { namespace: 'shop' }), '#/jobs/job_0195c3e8a4f17d2e9b6a51c072c9e1a4@us?ledger=us');
    // A ref addressed to a ledger the host does not list stays on the page's, which refuses it by name.
    assert.equal(routes.worker('wrk_0195c3e8a4f17d2e9b6a51c072c9e1a4@zz'), '#/workers/wrk_0195c3e8a4f17d2e9b6a51c072c9e1a4@zz?ledger=eu');
    assert.equal(onLedger(routes.jobs({ status: 'failed' }), 'us'), '#/jobs?ledger=us&status=failed');
    assert.equal(onLedger('#/jobs', 'us'), '#/jobs?ledger=us');
    assert.equal(onLedger('#/jobs?note=a?b&ns=shop', 'us'), '#/jobs?ledger=us&note=a%3Fb&ns=shop');
    assert.deepEqual(parseRouteHash('#/global'), { name: 'global' });
    assert.deepEqual(parseRouteHash('#/jobs?ledger=us'), { name: 'jobs' });
  } finally {
    openLedgers([], null);
  }
});

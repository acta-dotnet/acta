import { test } from 'node:test';
import assert from 'node:assert/strict';
import { get } from 'svelte/store';
import {
  api,
  ApiError,
  compareEventIds,
  controlRequest,
  fetchCapabilities,
  getJobInputJson,
  getJobPayload,
  getNamespace,
  online,
  payloadRoutes,
  permissionRefused,
  resetSessionForTests,
  saveCalendarDraft,
  sessionExpired
} from './api.ts';
import { openLedgers } from './ledger.ts';

(globalThis as unknown as { document: { baseURI: string } }).document = {
  baseURI: 'http://localhost/acta/'
};

test('api constructs a base-path URL and serializes nonblank query values', async () => {
  let requested = '';
  globalThis.fetch = (async (input: URL | RequestInfo) => {
    requested = String(input);
    return new Response('{"ok":true}', { status: 200 });
  }) as typeof fetch;

  await api('jobs', { status: 'failed', empty: '', missing: null, pageSize: 50, exact: true });

  const url = new URL(requested);
  assert.equal(url.pathname, '/acta/api/v1/jobs');
  assert.equal(url.searchParams.get('status'), 'failed');
  assert.equal(url.searchParams.get('pageSize'), '50');
  assert.equal(url.searchParams.get('exact'), 'true');
  assert.equal(url.searchParams.has('empty'), false);
  assert.equal(url.searchParams.has('missing'), false);
});

test('api appends one query entry per non-blank array member', async () => {
  let requested = '';
  globalThis.fetch = (async (input: URL | RequestInfo) => {
    requested = String(input);
    return new Response('{"ok":true}', { status: 200 });
  }) as typeof fetch;

  await api('jobs', { tag: ['env:prod', '', 'team'] });

  const url = new URL(requested);
  assert.deepEqual(url.searchParams.getAll('tag'), ['env:prod', 'team']);
});

test('controlRequest serializes a JSON body and required headers', async () => {
  let init: RequestInit | undefined;
  globalThis.fetch = (async (_input: URL | RequestInfo, requestInit?: RequestInit) => {
    init = requestInit;
    return new Response('{"action":"applied"}', { status: 200 });
  }) as typeof fetch;

  await controlRequest('jobs/J1/pause', { reasonMessage: 'maintenance' }, { action: 'not-found' });

  const headers = new Headers(init?.headers);
  assert.equal(init?.method, 'POST');
  assert.equal(init?.body, '{"reasonMessage":"maintenance"}');
  assert.equal(headers.get('content-type'), 'application/json');
  assert.equal(headers.get('accept'), 'application/json');
  assert.equal(headers.get('x-acta-control'), 'true');
});

test('api preserves parsed ProblemDetails on ApiError', async () => {
  globalThis.fetch = (async () =>
    new Response(
      JSON.stringify({ title: 'Query failed.', detail: 'Database unavailable.', traceId: 'trace-42', reasonCode: 'some-reason' }),
      { status: 503 }
    )) as typeof fetch;

  await assert.rejects(
    () => api('jobs'),
    (error: unknown) => {
      assert.ok(error instanceof ApiError);
      assert.equal(error.status, 503);
      assert.equal(error.title, 'Query failed.');
      assert.equal(error.detail, 'Database unavailable.');
      assert.equal(error.traceId, 'trace-42');
      assert.equal(error.reasonCode, 'some-reason');
      return true;
    }
  );
});

test('api reports a non-JSON error response by status', async () => {
  globalThis.fetch = (async () => new Response('upstream failed', { status: 502 })) as typeof fetch;

  await assert.rejects(
    () => api('jobs'),
    (error: unknown) => {
      assert.ok(error instanceof ApiError);
      assert.equal(error.message, 'HTTP 502');
      assert.equal(error.title, null);
      assert.equal(error.detail, null);
      assert.equal(error.traceId, null);
      assert.equal(error.reasonCode, null);
      return true;
    }
  );
});

test('api rejects empty, truncated, and non-JSON successful responses', async () => {
  for (const body of ['', '{"items":', 'upstream returned HTML']) {
    globalThis.fetch = (async () => new Response(body, { status: 200 })) as typeof fetch;

    await assert.rejects(
      () => api('jobs'),
      (error: unknown) => {
        assert.ok(error instanceof ApiError);
        assert.equal(error.status, 200);
        assert.equal(error.title, 'Invalid response.');
        assert.equal(error.detail, 'Expected a JSON response body.');
        return true;
      }
    );
  }
});

test('network failures mark the backend offline', async () => {
  online.set(true);
  globalThis.fetch = (async () => {
    throw new TypeError('fetch failed');
  }) as typeof fetch;

  await assert.rejects(() => api('jobs'), /fetch failed/);
  assert.equal(get(online), false);
});

test('abort failures do not mark the backend offline', async () => {
  online.set(true);
  globalThis.fetch = (async () => {
    throw Object.assign(new Error('aborted'), { name: 'AbortError' });
  }) as typeof fetch;

  const controller = new AbortController();
  controller.abort();
  await assert.rejects(() => api('jobs', {}, { signal: controller.signal }), /aborted/);
  assert.equal(get(online), true);
});

test('any HTTP response marks the backend online even when it is an error', async () => {
  online.set(false);
  globalThis.fetch = (async () => new Response(null, { status: 500 })) as typeof fetch;

  await assert.rejects(() => api('jobs'), ApiError);
  assert.equal(get(online), true);
});

test('controlRequest accepts typed 404, 409, and 422 outcomes and 201 creations', async () => {
  const responses = [
    new Response('{"action":"not-found"}', { status: 404 }),
    new Response('{"action":"rejected"}', { status: 409 }),
    new Response('{"action":"applied","version":3,"contentHash":"h3","problems":[]}', { status: 201 }),
    new Response('{"action":"rejected","version":null,"contentHash":null,"problems":["$.timeZone: required."]}', { status: 422 })
  ];
  globalThis.fetch = (async () => responses.shift()!) as typeof fetch;

  const notFound = await controlRequest('jobs/J1/pause', {}, { action: 'not-found' });
  const rejected = await controlRequest('jobs/J1/pause', {}, { action: 'not-found' });
  const createdDraft = await saveCalendarDraft('billing', 'office-hours', 'availability', '{}', 2);
  const invalidDraft = await saveCalendarDraft('billing', 'office-hours', 'availability', '{}', 2);

  assert.equal(notFound.action, 'not-found');
  assert.equal(rejected.action, 'rejected');
  assert.equal(createdDraft.action, 'applied');
  assert.equal(createdDraft.version, 3);
  assert.equal(invalidDraft.action, 'rejected');
  assert.deepEqual(invalidDraft.problems, ['$.timeZone: required.']);
});

test('a not-found problem that says what may have happened reads its title, then its detail', () => {
  const hint = 'The ref was minted at 2026-07-14T07:58:41.512Z.';

  assert.equal(new ApiError(404, 'Job not found.', hint, null).message, `Job not found. ${hint}`);
  assert.equal(new ApiError(404, 'Job not found.', null, null).message, 'Job not found.');
  assert.equal(new ApiError(400, 'Invalid request.', 'jobRef is not a valid job ref.', null).message, 'jobRef is not a valid job ref.');
});

test('controlRequest keeps the typed fallback for a malformed accepted error response', async () => {
  globalThis.fetch = (async () => new Response('upstream returned HTML', { status: 404 })) as typeof fetch;

  const result = await controlRequest('jobs/J1/pause', {}, { action: 'not-found' });

  assert.equal(result.action, 'not-found');
});

test('getNamespace reads the namespace route and answers null for its 404', async () => {
  const requested: string[] = [];
  const responses = [
    new Response('{"jobNamespace":"billing","status":"active","ownerTeam":null,"description":null,"deploymentVersion":null,"version":3}', { status: 200 }),
    new Response('{"title":"Namespace not found."}', { status: 404 }),
    new Response('{"title":"Invalid request."}', { status: 400 })
  ];
  globalThis.fetch = (async (input: URL | RequestInfo) => {
    requested.push(new URL(String(input)).pathname);
    return responses.shift()!;
  }) as typeof fetch;

  const found = await getNamespace('billing');
  const missing = await getNamespace('nobody');

  assert.equal(requested[0], '/acta/api/v1/namespaces/billing');
  assert.equal(found?.version, 3);
  assert.equal(missing, null);
  await assert.rejects(
    () => getNamespace('bad name'),
    (error: unknown) => error instanceof ApiError && error.status === 400
  );
});

test('getJobInputJson reads the stored json input as text and answers null for every other answer', async () => {
  const requested: string[] = [];
  const responses = [
    new Response('{"id": 9007199254740993}', {
      status: 200,
      headers: { 'Content-Type': 'application/octet-stream', 'X-Acta-Payload-Format': '1' }
    }),
    new Response(new Uint8Array([1, 2, 3]), {
      status: 200,
      headers: { 'Content-Type': 'application/octet-stream', 'X-Acta-Payload-Format': '2' }
    }),
    new Response(null, { status: 204 }),
    new Response('{"title":"Job not found."}', { status: 404 }),
    new Response('{"title":"Invalid request.","detail":"jobRef is not a valid job ref."}', { status: 400 })
  ];
  globalThis.fetch = (async (input: URL | RequestInfo) => {
    requested.push(new URL(String(input)).pathname);
    return responses.shift()!;
  }) as typeof fetch;

  assert.equal(await getJobInputJson('job_1'), '{"id": 9007199254740993}');
  assert.equal(await getJobInputJson('job_1'), null);
  assert.equal(await getJobInputJson('job_1'), null);
  assert.equal(await getJobInputJson('job_2'), null);
  await assert.rejects(
    () => getJobInputJson('bad'),
    (error: unknown) => error instanceof ApiError && error.status === 400 && error.detail === 'jobRef is not a valid job ref.'
  );
  assert.equal(requested[0], '/acta/api/v1/jobs/job_1/input');
});

test('getJobPayload reads a payload route: json as its exact text, bytes as base64 under their format id', async () => {
  const requested: string[] = [];
  const limit = 16;
  const bytes = (formatId: string | null, contentType = 'application/octet-stream') =>
    new Response(new Uint8Array([65, 99, 105]), {
      status: 200,
      headers: formatId === null ? { 'Content-Type': contentType } : { 'Content-Type': contentType, 'X-Acta-Payload-Format': formatId }
    });
  const jsonBytes = (text: string, extra: Record<string, string> = {}) =>
    new Response(text, {
      status: 200,
      headers: { 'Content-Type': 'application/octet-stream', 'X-Acta-Payload-Format': '1', ...extra }
    });
  const responses = [
    jsonBytes('{"count": 9007199254740993}'),
    bytes('2'),
    bytes('1'),
    bytes('200'),
    new Response(null, { status: 204 }),
    new Response('{"title":"Job not found."}', { status: 404 }),
    new Response('{"title":"Invalid request.","detail":"kind is not a valid checkpoint kind."}', { status: 400 }),
    bytes(null),
    bytes(''),
    bytes(null, 'text/html'),
    jsonBytes('{}', { 'Content-Length': '17' }),
    jsonBytes('"0123456789abcdef"')
  ];
  globalThis.fetch = (async (input: URL | RequestInfo) => {
    requested.push(new URL(String(input)).pathname);
    return responses.shift()!;
  }) as typeof fetch;
  const read = (path: string) => getJobPayload(path, { limit: 64 });
  const notPayload = (error: unknown) => error instanceof ApiError && error.title === 'Not a payload.';

  assert.deepEqual(await read(payloadRoutes.checkpointValue('job_1', 'variable', 'counter')), {
    kind: 'json',
    text: '{"count": 9007199254740993}'
  });
  assert.deepEqual(await read(payloadRoutes.checkpointValue('job_1', 'child', 'sys.child.0193a4f2c7e87b10a2b4c6d8e0f13579')), {
    kind: 'bytes',
    formatId: 2,
    base64: 'QWNp'
  });
  assert.deepEqual(await read(payloadRoutes.input('job_1')), { kind: 'bytes', formatId: 1, base64: 'QWNp' });
  assert.deepEqual(await read(payloadRoutes.result('job_1')), { kind: 'bytes', formatId: 200, base64: 'QWNp' });
  assert.deepEqual(await read(payloadRoutes.result('job_1')), { kind: 'none' });
  // A job purged meanwhile is the app's usual not-found error, not an empty payload.
  await assert.rejects(() => read(payloadRoutes.result('job_2')), (error: unknown) => error instanceof ApiError && error.status === 404);
  await assert.rejects(
    () => read(payloadRoutes.checkpointValue('job_1', 'signals', 'approval')),
    (error: unknown) => error instanceof ApiError && error.status === 400 && error.detail === 'kind is not a valid checkpoint kind.'
  );
  // Bytes without their format header (missing or blank), and any other content type, are not a payload.
  await assert.rejects(() => read(payloadRoutes.result('job_1')), notPayload);
  await assert.rejects(() => read(payloadRoutes.result('job_1')), notPayload);
  await assert.rejects(() => read(payloadRoutes.result('job_1')), notPayload);
  // Past the limit by its declared length, or by the bytes that arrive when none is declared.
  assert.deepEqual(await getJobPayload(payloadRoutes.result('job_1'), { limit }), { kind: 'over', byteLength: 17 });
  assert.deepEqual(await getJobPayload(payloadRoutes.result('job_1'), { limit }), { kind: 'over', byteLength: 18 });
  assert.deepEqual(requested.slice(0, 4), [
    '/acta/api/v1/jobs/job_1/checkpoints/variable/counter/value',
    '/acta/api/v1/jobs/job_1/checkpoints/child/sys.child.0193a4f2c7e87b10a2b4c6d8e0f13579/value',
    '/acta/api/v1/jobs/job_1/input',
    '/acta/api/v1/jobs/job_1/result'
  ]);
});

// The requests one call makes, each as its path and the ledger it names; the answers are scripted by the test.
function ledgerCalls(answer: (ledger: string | null, path: string) => Response) {
  const calls: string[] = [];
  globalThis.fetch = (async (input: URL | RequestInfo, init?: RequestInit) => {
    const ledger = new Headers(init?.headers).get('X-Acta-Ledger');
    const path = new URL(String(input)).pathname.replace('/acta/api/v1/', '');
    calls.push(`${path} ${ledger ?? '-'}`);
    return answer(ledger, path);
  }) as typeof fetch;
  return calls;
}

const fleet = [
  { ledgerName: 'eu', isHome: true },
  { ledgerName: 'us', isHome: false }
];

test('every call names the ledger the page is on, the one it is given, or none', async () => {
  const calls = ledgerCalls((_ledger, path) =>
    path.endsWith('/input') || path.endsWith('/result')
      ? new Response('{"ok":true}', {
          status: 200,
          headers: { 'Content-Type': 'application/octet-stream', 'X-Acta-Payload-Format': '1' }
        })
      : new Response('{"action":"applied"}', { status: 200, headers: { 'Content-Type': 'application/json' } })
  );
  try {
    await api('jobs');
    openLedgers(fleet, 'us');
    await api('jobs');
    await api('overview', {}, { ledger: 'eu' });
    await api('ledgers', {}, { ledger: null });
    await controlRequest('jobs/J1/pause', {}, { action: 'not-found' });
    await getJobInputJson('job_1');
    await getJobPayload(payloadRoutes.result('job_1'), { limit: 64 });

    assert.deepEqual(calls, ['jobs -', 'jobs us', 'overview eu', 'ledgers -', 'jobs/J1/pause us', 'jobs/job_1/input us', 'jobs/job_1/result us']);
  } finally {
    openLedgers([], null);
  }
});

test("capabilities are the ledger's, with the host's confirmation header, and controls only where both have them on", async () => {
  const body = (ledgerName: string, controlsEnabled: boolean, confirmationHeader: string) =>
    JSON.stringify({ controlsEnabled, provider: 'sqlite', schema: 'acta', confirmationHeader, permissions: ['acta.read'], ledger: { ledgerName } });
  const calls = ledgerCalls((ledger) =>
    new Response(ledger === 'us' ? body('us', true, 'X-Us') : body('eu', false, 'X-Eu'), { status: 200 })
  );
  try {
    // On the host's own ledger the host's answer is the whole of it: one read.
    openLedgers(fleet, 'eu');
    assert.equal((await fetchCapabilities()).ledger?.ledgerName, 'eu');
    assert.deepEqual(calls.splice(0), ['capabilities -']);

    openLedgers(fleet, 'us');
    const there = await fetchCapabilities();
    assert.deepEqual(calls.splice(0), ['capabilities -', 'capabilities us']);
    assert.deepEqual([there.ledger?.ledgerName, there.controlsEnabled, there.confirmationHeader], ['us', false, 'X-Eu']);

    let sent: Headers | undefined;
    globalThis.fetch = (async (_input: URL | RequestInfo, init?: RequestInit) => {
      sent = new Headers(init?.headers);
      return new Response('{"action":"applied"}', { status: 200 });
    }) as typeof fetch;
    await controlRequest('jobs/J1/pause', {}, { action: 'not-found' });
    assert.equal(sent?.get('X-Eu'), 'true');
    assert.equal(sent?.has('X-Us'), false);
  } finally {
    openLedgers([], null);
    globalThis.fetch = (async () =>
      new Response('{"controlsEnabled":true,"provider":"sqlite","schema":"acta","confirmationHeader":"X-Acta-Control","permissions":[],"ledger":null}', { status: 200 })) as typeof fetch;
    await fetchCapabilities();
  }
});

test("another ledger's permissions are the ones the host grants as well", async () => {
  const body = (ledgerName: string, permissions: string[]) =>
    JSON.stringify({ controlsEnabled: true, provider: 'sqlite', schema: 'acta', confirmationHeader: 'X-Acta-Control', permissions, ledger: { ledgerName } });
  ledgerCalls((ledger) => new Response(ledger === 'us' ? body('us', ['acta.read', 'acta.control']) : body('eu', ['acta.read']), { status: 200 }));
  try {
    // The host refuses a control the ledger would take, so none shows.
    openLedgers(fleet, 'us');
    assert.deepEqual((await fetchCapabilities()).permissions, ['acta.read']);
  } finally {
    openLedgers([], null);
    globalThis.fetch = (async () =>
      new Response('{"controlsEnabled":true,"provider":"sqlite","schema":"acta","confirmationHeader":"X-Acta-Control","permissions":[],"ledger":null}', { status: 200 })) as typeof fetch;
    await fetchCapabilities();
  }
});

test("a 401 a ledger answered is that ledger's: the session stands, and the host's own calls go on", async () => {
  ledgerCalls((ledger) =>
    ledger === 'us'
      ? new Response('', { status: 401, headers: { 'X-Acta-Ledger': 'us' } })
      : new Response('{"items":[]}', { status: 200 })
  );
  try {
    openLedgers(fleet, 'us');
    const refused = (error: unknown) =>
      error instanceof ApiError && error.status === 401 && error.message === "Ledger 'us' did not accept this sign-in.";

    await assert.rejects(() => api('jobs'), refused);
    await assert.rejects(() => getJobInputJson('job_1'), refused);
    assert.equal(get(sessionExpired), false);
    assert.deepEqual(await api('ledgers', {}, { ledger: null }), { items: [] });
  } finally {
    openLedgers([], null);
  }
});

test("a 403 asks for the caller's permissions again, but the capabilities read's own 403 does not", async () => {
  globalThis.fetch = (async () =>
    new Response('{"title":"Permission denied.","detail":"This operation needs the acta.control permission."}', {
      status: 403
    })) as typeof fetch;
  const before = get(permissionRefused);

  await assert.rejects(() => controlRequest('jobs/J1/pause', {}, { action: 'not-found' }));
  assert.equal(get(permissionRefused), before + 1);
  await assert.rejects(() => api('capabilities'));
  assert.equal(get(permissionRefused), before + 1);
});

// Last in the file: the session gate is module state, so this test resets it on the way out.
test('a 401 ends the session: later calls fail without a request until the page reloads', async () => {
  let calls = 0;
  globalThis.fetch = (async () => {
    calls++;
    return new Response('', { status: 401 });
  }) as typeof fetch;
  const ended = (error: unknown) =>
    error instanceof ApiError && error.status === 401 && error.message === 'Reload to sign in again.';

  try {
    await assert.rejects(() => api('jobs'), ended);
    assert.equal(get(sessionExpired), true);
    await assert.rejects(() => api('overview'), ended);
    await assert.rejects(() => controlRequest('jobs/J1/pause', {}, { action: 'not-found' }), ended);
    await assert.rejects(() => getJobInputJson('job_1'), ended);
    assert.equal(calls, 1);
  } finally {
    resetSessionForTests();
  }
});

// A host that guards the dashboard with its own cookie sign-in answers a lapsed session with a redirect, not a 401.
test('a redirect to the sign-in page ends the session and is never followed or read as data', async () => {
  let calls = 0;
  let mode: RequestRedirect | undefined;
  globalThis.fetch = (async (_input: URL | RequestInfo, init?: RequestInit) => {
    calls++;
    mode = init?.redirect;
    return new Response('<html>Sign in</html>', { status: 302, headers: { Location: '/account/login' } });
  }) as typeof fetch;
  const ended = (error: unknown) =>
    error instanceof ApiError && error.status === 401 && error.message === 'Reload to sign in again.';

  try {
    await assert.rejects(() => api('jobs'), ended);
    assert.equal(mode, 'manual');
    assert.equal(get(sessionExpired), true);
    await assert.rejects(() => api('overview'), ended);
    assert.equal(calls, 1);
  } finally {
    resetSessionForTests();
  }
});

test('compareEventIds orders ids as the numbers they spell, past 2^53 and across a change of length', () => {
  // As numbers the two ids past 2^53 are one value.
  assert.ok(compareEventIds('9007199254740992', '9007199254740993') < 0);
  assert.ok(compareEventIds('9007199254740993', '9007199254740992') > 0);
  assert.ok(compareEventIds('99', '100') < 0);
  assert.ok(compareEventIds('100', '99') > 0);
  assert.equal(compareEventIds('42', '42'), 0);
  assert.deepEqual(['100', '9007199254740993', '9', '9007199254740992'].sort(compareEventIds), [
    '9',
    '100',
    '9007199254740992',
    '9007199254740993'
  ]);
});

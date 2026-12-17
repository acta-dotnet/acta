import { fireEvent, render, screen } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import DefinitionDetailHarness from '../test/DefinitionDetailHarness.svelte';

const jobNamespace = 'billing';
const jobName = 'send-invoice';

const definition = {
  jobNamespace,
  jobName,
  version: 3,
  status: 'active',
  inputTypeName: 'SendInvoiceInput',
  resultTypeName: 'SendInvoiceResult',
  createdDeploymentVersion: '1.4.0+b81d04e',
  scheduledDelivery: 'per-occurrence',
  firingFailurePolicy: 'pause',
  priority: 'normal',
  priorityEffective: 'normal',
  maxAttempts: 5,
  maxAttemptsEffective: 5,
  concurrencyLimit: null,
  concurrencyLimitEffective: null,
  rateLimit: null,
  rateLimitEffective: null,
  rateName: null,
  backoff: 'exponential',
  backoffEffective: 'exponential',
  executionTimeoutSeconds: 300,
  executionTimeoutSecondsEffective: 300,
  deadlineSeconds: null,
  deadlineSecondsEffective: null,
  deadlineBehavior: 'fail',
  deadlineBehaviorEffective: 'fail',
  jobRetentionSeconds: 86400,
  jobRetentionSecondsEffective: 86400,
  eventRecording: 'audit',
  eventRecordingEffective: 'audit',
  alertProfile: 'default',
  alertProfileEffective: 'default',
  alertChannelName: null,
  alertChannelNameEffective: null,
  runbookUrl: null,
  runbookUrlEffective: null,
  displayName: null,
  displayNameEffective: null,
  description: null,
  descriptionEffective: null,
  overrides: {
    priority: null,
    maxAttempts: null,
    concurrencyLimit: null,
    rateLimit: null,
    backoff: null,
    executionTimeoutSeconds: null,
    deadlineSeconds: null,
    deadlineBehavior: null,
    jobRetentionSeconds: null,
    eventRecording: null,
    alertProfile: null,
    alertChannelName: null,
    runbookUrl: null,
    displayName: null,
    description: null
  }
};

// The open Performance panel's read: a range with no executions.
const performanceResponse = () =>
  new Response(
    JSON.stringify({
      fromUtc: '2026-07-14T08:00:00Z',
      toUtc: '2026-07-14T08:30:00Z',
      intervalSeconds: 1800,
      executionsHasMore: false,
      oldestAtUtc: null,
      succeeded: { executionCount: 0, p50Ms: null, p95Ms: null, p99Ms: null },
      failed: { executionCount: 0, p50Ms: null, p95Ms: null, p99Ms: null },
      succeededBins: [],
      failedBins: [],
      intervals: []
    }),
    { status: 200 }
  );

function pagedResponse(items: unknown[]) {
  return new Response(
    JSON.stringify({ items, nextCursor: null, hasMore: false, pageSize: 20, totalCount: items.length }),
    { status: 200 }
  );
}

function definitionEvent(overrides: Record<string, unknown>) {
  return {
    eventId: '0',
    eventCode: 'definition.overrides-updated',
    createdAtUtc: '2026-07-14T08:00:00Z',
    jobNamespace,
    entity: 'definition',
    entityId: '12',
    subject: `${jobNamespace}/${jobName}`,
    jobName,
    jobRef: null,
    lineageRootJobRef: null,
    tenantName: null,
    workerRef: null,
    executionNumber: null,
    durationMs: null,
    message: null,
    actor: 'marko',
    detailsText: null,
    ...overrides
  };
}

const overrideEvent = definitionEvent({ eventId: '1', message: 'Raised max attempts for the holiday backlog' });

const retiredEvent = definitionEvent({
  eventId: '3',
  eventCode: 'definition.retired',
  createdAtUtc: '2026-07-15T08:00:00Z',
  message: 'Handler left the build'
});

const executionEvent = definitionEvent({
  eventId: '2',
  eventCode: 'job.execution-succeeded',
  createdAtUtc: '2026-07-14T09:00:00Z',
  entity: 'job',
  entityId: '77',
  subject: 'job_019f9b3509487d1b911f2020158384a3',
  jobRef: 'job_019f9b3509487d1b911f2020158384a3',
  executionNumber: 1,
  durationMs: 40,
  detailsText: null
});

// The page's overrides and retire are admin, so the tests that use them answer as an admin caller.
const adminCapabilities = () =>
  new Response(
    JSON.stringify({
      controlsEnabled: true,
      engineVersion: 'v',
      provider: 'sqlite',
      confirmationHeader: 'X-Acta-Control',
      permissions: ['acta.read', 'acta.admin']
    }),
    { status: 200 }
  );

// The open Performance panel's reads: its performance, and the namespace's deployments, none, so an override event is
// never read as one.
const panelResponse = (url: URL) =>
  url.pathname.endsWith('/performance')
    ? performanceResponse()
    : url.searchParams.get('eventCode') === 'namespace.deployed'
      ? pagedResponse([])
      : null;

function stubFetch(handler: (url: URL) => Response) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(input as string | URL);
      return panelResponse(url) ?? handler(url);
    })
  );
}

describe('DefinitionDetail change history', () => {
  it('requests each definition-change event code, not the unfiltered job-lineage stream', async () => {
    const calls: URL[] = [];
    stubFetch((url) => {
      calls.push(url);
      if (url.pathname.endsWith('/events')) return pagedResponse([overrideEvent]);
      return new Response(JSON.stringify(definition), { status: 200 });
    });

    render(DefinitionDetailHarness, { jobNamespace, jobName });
    await screen.findByText(jobName);

    const codes = calls.filter((url) => url.pathname.endsWith('/events')).map((url) => url.searchParams.get('eventCode'));
    expect(codes).toContain('definition.overrides-updated');
    expect(codes).toContain('definition.retired');
    expect(codes).not.toContain(null);
  });

  it('renders the definition-change events and none of the execution noise for the same definition', async () => {
    stubFetch((url) => {
      if (url.pathname.endsWith('/events')) {
        // The unfiltered URL is what the flooded panel used to hit; only the two filtered requests
        // should ever be issued, and only they return definition-change rows.
        const code = url.searchParams.get('eventCode');
        if (code === 'definition.overrides-updated') return pagedResponse([overrideEvent]);
        if (code === 'definition.retired') return pagedResponse([retiredEvent]);
        return pagedResponse([executionEvent]);
      }
      return new Response(JSON.stringify(definition), { status: 200 });
    });

    render(DefinitionDetailHarness, { jobNamespace, jobName });

    expect(await screen.findByText('Raised max attempts for the holiday backlog')).toBeTruthy();
    expect(await screen.findByText('Handler left the build')).toBeTruthy();
    expect(screen.getAllByText('marko')).toHaveLength(2);
    expect(screen.queryByText('job.execution-succeeded')).toBeNull();
  });

  it('shows the empty-history text when the definition has no override events', async () => {
    stubFetch((url) => {
      if (url.pathname.endsWith('/events')) return pagedResponse([]);
      return new Response(JSON.stringify(definition), { status: 200 });
    });

    render(DefinitionDetailHarness, { jobNamespace, jobName });

    expect(await screen.findByText('No recorded policy changes.')).toBeTruthy();
  });
});

describe('DefinitionDetail performance', () => {
  it('opens the performance panel, and the page refresh reads it again', async () => {
    stubFetch((url) => (url.pathname.endsWith('/events') ? pagedResponse([]) : new Response(JSON.stringify(definition), { status: 200 })));
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    expect(await screen.findByText('No finished executions in this window.')).toBeTruthy();
    const reads = () => vi.mocked(fetch).mock.calls.filter(([input]) => String(input).includes('/performance')).length;
    expect(reads()).toBe(1);
    await fireEvent.click(screen.getByRole('button', { name: 'Refresh now' }));
    await vi.waitFor(() => expect(reads()).toBe(2));
  });
});

describe('DefinitionDetail retire', () => {
  function stubDetail(row: Record<string, unknown>, calls: { url: URL; init?: RequestInit }[] = []) {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(input as string | URL);
        calls.push({ url, init });
        if (url.pathname.endsWith('/capabilities')) return adminCapabilities();
        if (url.pathname.endsWith('/retire')) {
          return new Response(
            JSON.stringify({ action: 'applied' }),
            { status: 200 }
          );
        }
        const panel = panelResponse(url);
        if (panel) return panel;
        if (url.pathname.endsWith('/events')) return pagedResponse([]);
        return new Response(JSON.stringify(row), { status: 200 });
      })
    );
    return calls;
  }

  it('shows what a schedule on the definition delivers and what a failed firing does', async () => {
    stubDetail(definition);
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    expect(await screen.findByText('per-occurrence')).toBeTruthy();
    expect(screen.getByText('pause')).toBeTruthy();
  });

  it('offers no override or retire action to a caller without admin', async () => {
    stubFetch((url) =>
      url.pathname.endsWith('/capabilities')
        ? new Response(
            JSON.stringify({ controlsEnabled: true, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read', 'acta.control'] }),
            { status: 200 }
          )
        : url.pathname.endsWith('/events')
          ? pagedResponse([])
          : new Response(JSON.stringify(definition), { status: 200 })
    );
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    expect(await screen.findByText('Changing overrides or retiring a definition needs the acta.admin permission.')).toBeTruthy();
    expect(screen.queryByText('Retire definition')).toBeNull();
    expect(screen.queryByText('Save overrides')).toBeNull();
  });

  it('offers the retire action on an active definition', async () => {
    stubDetail(definition);
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    const button = (await screen.findByText('Retire definition')) as HTMLButtonElement;
    expect(button.disabled).toBe(false);
  });

  it('hides the retire action once the definition is retired', async () => {
    stubDetail({ ...definition, status: 'retired' });
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    await screen.findByText('retired');
    expect(screen.queryByText('Retire definition')).toBeNull();
  });

  it('posts the retire with the version it read and the typed reason', async () => {
    const calls = stubDetail(definition);
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    await fireEvent.click(await screen.findByText('Retire definition'));
    await fireEvent.input(screen.getByLabelText(/Reason \(required/), { target: { value: 'handler dropped' } });
    await fireEvent.click(screen.getByText('Retire and cancel queued jobs'));

    await screen.findByText('Definition retired.');
    const retire = calls.find((call) => call.url.pathname.endsWith('/retire'));
    expect(retire).toBeTruthy();
    expect(retire!.init?.method).toBe('POST');
    expect(JSON.parse(String(retire!.init?.body))).toEqual({ expectedVersion: 3, reasonMessage: 'handler dropped' });
  });
});

describe('DefinitionDetail retention', () => {
  it('labels a retention of 2,147,483,647 seconds "never" and shows any other as its number', async () => {
    stubFetch((url) =>
      url.pathname.endsWith('/events')
        ? pagedResponse([])
        : new Response(
            JSON.stringify({ ...definition, jobRetentionSeconds: 2147483647, jobRetentionSecondsEffective: 86400 }),
            { status: 200 }
          )
    );
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    const row = (await screen.findByText('Retention (s)')).closest('tr')!;
    const cells = Array.from(row.querySelectorAll('td')).map((cell) => cell.textContent?.trim());
    expect(cells[1]).toBe('never');
    expect(cells[3]).toBe('86400');
  });
});

describe('DefinitionDetail overrides', () => {
  it('seeds each override input from the read\'s overrides and saves every member, a blank one as null', async () => {
    const calls: { url: URL; init?: RequestInit }[] = [];
    const overrides = { ...definition.overrides, maxAttempts: 7 };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(input as string | URL);
        calls.push({ url, init });
        if (url.pathname.endsWith('/capabilities')) return adminCapabilities();
        if (url.pathname.endsWith('/overrides')) return new Response(JSON.stringify({ action: 'applied', version: 4 }), { status: 200 });
        const panel = panelResponse(url);
        if (panel) return panel;
        if (url.pathname.endsWith('/events')) return pagedResponse([]);
        return new Response(JSON.stringify({ ...definition, maxAttemptsEffective: 7, overrides }), { status: 200 });
      })
    );
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    await screen.findByDisplayValue('7');
    const inputs = screen.getAllByPlaceholderText('inherit') as HTMLInputElement[];
    expect(inputs.map((field) => field.value)).toEqual(['', '7', ...Array(13).fill('')]);
    await fireEvent.click(screen.getByText('Save overrides'));
    await screen.findByText('Definition overrides applied.');

    const put = calls.find((call) => call.url.pathname.endsWith('/overrides'));
    expect(put!.init?.method).toBe('PUT');
    expect(JSON.parse(String(put!.init?.body)).overrides).toStrictEqual(overrides);
  });

  // parseInt read "86,400" as 86 and "30d" as 30, and the save reported them applied.
  it.each(['86,400', '30d', '1o', 'ten', '-5', '1.5'])('refuses "%s" in a number field and sends nothing', async (typed) => {
    const calls: URL[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        calls.push(url);
        if (url.pathname.endsWith('/capabilities')) return adminCapabilities();
        const panel = panelResponse(url);
        if (panel) return panel;
        if (url.pathname.endsWith('/events')) return pagedResponse([]);
        return new Response(JSON.stringify(definition), { status: 200 });
      })
    );
    render(DefinitionDetailHarness, { jobNamespace, jobName });

    await screen.findByText('Save overrides');
    const inputs = screen.getAllByPlaceholderText('inherit') as HTMLInputElement[];
    // FIELDS order: the ninth field is Retention (s).
    await fireEvent.input(inputs[8], { target: { value: typed } });
    await fireEvent.click(screen.getByText('Save overrides'));

    await screen.findByText('Retention (s) takes a whole number, or leave it blank to inherit.');
    expect(calls.some((url) => url.pathname.endsWith('/overrides'))).toBe(false);
  });
});

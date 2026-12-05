import { render, screen } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import WorkerDetailHarness from '../test/WorkerDetailHarness.svelte';

const worker = {
  workerRef: 'wrk_019f9b3508007e4dbfd13d9d20bc81f4',
  jobNamespace: 'billing',
  status: 'active',
  hostName: 'host-a',
  deploymentVersion: 'deploy-1',
  engineVersion: 'engine-1',
  dotnetVersion: '.NET 10',
  processId: 4242,
  maxConcurrentExecutors: 8,
  lastSeenAtUtc: '2026-07-14T08:00:00Z',
  stale: false,
  startedAtUtc: '2026-07-14T07:00:00Z',
  modifiedAtUtc: '2026-07-14T08:00:00Z'
};

// The reads of the worker's lifecycle trail, one per event code.
const historyReads = () => vi.mocked(fetch).mock.calls.filter(([input]) => new URL(input as string | URL).pathname.endsWith('/events'));

describe('WorkerDetail', () => {
  it('shows a loading state before the worker response arrives', async () => {
    vi.stubGlobal('fetch', vi.fn(() => new Promise(() => {})));
    render(WorkerDetailHarness, { workerRef: worker.workerRef });

    // StateView holds the loading line back briefly so fast loads never flash it.
    expect(await screen.findByText('Loading worker...')).toBeTruthy();
  });

  it('renders durable worker identity and lifecycle evidence', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(worker), { status: 200 })));
    render(WorkerDetailHarness, { workerRef: worker.workerRef });

    expect(await screen.findByText('Live and eligible to claim jobs in its namespace.')).toBeTruthy();
    expect(screen.getByText('host-a')).toBeTruthy();
    expect(screen.getByText('deploy-1')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Namespace' }).getAttribute('href')).toContain('ns=billing');
    await vi.waitFor(() => expect(historyReads()).toHaveLength(3));
  });

  it('shows a request error without replacing it with a not-found state', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ title: 'Backend unavailable', detail: 'Try again later.' }), { status: 503 }))
    );
    render(WorkerDetailHarness, { workerRef: worker.workerRef });

    expect(await screen.findByText('Try again later.')).toBeTruthy();
    expect(screen.queryByText(/not found/)).toBeNull();
  });

  it("shows the API's sentence for a ref addressed to another ledger, with nothing to retry", async () => {
    const detail = `${worker.workerRef} is addressed to ledger 'zz', and this database is ledger 'eu'.`;
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ title: 'Invalid request.', status: 400, detail, reasonCode: 'ledger-mismatch' }), { status: 400 }))
    );
    render(WorkerDetailHarness, { workerRef: worker.workerRef + '@zz' });

    expect(await screen.findByText(detail)).toBeTruthy();
    expect(screen.getByRole('heading', { level: 1, name: 'Worker' })).toBeTruthy();
    // It reads as the not-found line does, not as an error to retry.
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(screen.queryByText('Update failed')).toBeNull();
  });

  it('shows a malformed ref as an error to retry', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ title: 'Invalid request.', status: 400, detail: 'workerRef is not a valid worker ref.' }), { status: 400 }))
    );
    render(WorkerDetailHarness, { workerRef: 'not-a-ref' });

    expect(await screen.findByText('workerRef is not a valid worker ref.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy();
  });

  it('shows a missing worker as not found, naming the ref', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ title: 'Worker not found.', status: 404 }), { status: 404 })));
    render(WorkerDetailHarness, { workerRef: worker.workerRef });

    expect(await screen.findByText(`Worker ${worker.workerRef} not found.`)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  it('reads no lifecycle history for a worker that is not found', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ title: 'Worker not found.', status: 404 }), { status: 404 })));
    render(WorkerDetailHarness, { workerRef: worker.workerRef });

    expect(await screen.findByText(`Worker ${worker.workerRef} not found.`)).toBeTruthy();
    expect(historyReads()).toHaveLength(0);
  });
});

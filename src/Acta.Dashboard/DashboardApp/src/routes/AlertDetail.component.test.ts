import { render, screen } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import AlertDetailHarness from '../test/AlertDetailHarness.svelte';

const alertRef = 'alr_019f9b3508007e4dbfd13d9d20bc81f4';

// An automatic alert about a failed job, sent once; retryAfterUtc then holds the next send, which depends on the status.
function alert(deliveryStatus: string, retryCount: number) {
  return {
    alertRef,
    jobNamespace: 'shipping',
    jobRef: 'job_019f71ce69e07b85bf41fc7bf0562502',
    severity: 'error',
    kind: 'final-failure',
    title: "Job 'print-label' failed",
    message: 'Terminal failure: Printer offline.',
    channelName: 'default',
    occurrenceCount: 1,
    resolvedAtUtc: null,
    deliveryStatus,
    retryCount,
    retryAfterUtc: '2026-11-09T05:51:00Z',
    createdAtUtc: '2026-11-08T05:51:00Z',
    modifiedAtUtc: '2026-11-08T05:51:00Z',
    acknowledgedAtUtc: null,
    deduplicationKey: null
  };
}

function serve(body: unknown, status = 200) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(input as string | URL);
      if (url.pathname.endsWith('/capabilities')) {
        return new Response(JSON.stringify({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] }), { status: 200 });
      }
      return new Response(JSON.stringify(body), { status });
    })
  );
}

describe('AlertDetail', () => {
  it('names a delivered alert\'s next send as its reminder, not a next attempt', async () => {
    serve(alert('delivered', 0));
    render(AlertDetailHarness, { alertRef });

    expect(await screen.findByText('Next reminder')).toBeTruthy();
    expect(screen.queryByText('Next attempt')).toBeNull();
  });

  it('names a deferred send\'s next try as its next attempt', async () => {
    serve(alert('retrying', 2));
    render(AlertDetailHarness, { alertRef });

    expect(await screen.findByText('Next attempt')).toBeTruthy();
    expect(screen.queryByText('Next reminder')).toBeNull();
  });

  it("shows the API's sentence for a ref addressed to another ledger, with nothing to retry", async () => {
    const detail = `${alertRef} is addressed to ledger 'zz', and this database is ledger 'eu'.`;
    serve({ title: 'Invalid request.', status: 400, detail, reasonCode: 'ledger-mismatch' }, 400);
    render(AlertDetailHarness, { alertRef: alertRef + '@zz' });

    expect(await screen.findByText(detail)).toBeTruthy();
    expect(screen.getByRole('heading', { level: 1, name: 'Alert' })).toBeTruthy();
    // It reads as the not-found line does, not as an error to retry.
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(screen.queryByText('Update failed')).toBeNull();
  });

  it('shows a malformed ref as an error to retry', async () => {
    serve({ title: 'Invalid request.', status: 400, detail: 'alertRef is not a valid alert ref.' }, 400);
    render(AlertDetailHarness, { alertRef: 'not-a-ref' });

    expect(await screen.findByText('alertRef is not a valid alert ref.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy();
  });

  it('shows a missing alert as not found, naming the ref', async () => {
    serve({ title: 'Alert not found.', status: 404 }, 404);
    render(AlertDetailHarness, { alertRef });

    expect(await screen.findByText(`Alert ${alertRef} not found.`)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });
});

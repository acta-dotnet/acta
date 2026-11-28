import { render, screen } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import JobDetailHarness from '../test/JobDetailHarness.svelte';

const jobRef = 'job_019f9b3509487d1b911f2020158384a3';

// The job's detail read answers the problem; capabilities answers a reader's.
function serve(problem: Record<string, unknown>, status: number) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      if (new URL(input as string | URL).pathname.endsWith('/capabilities')) {
        return new Response(JSON.stringify({ controlsEnabled: false, provider: 'sqlite', schema: 'acta', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] }), { status: 200 });
      }
      return new Response(JSON.stringify(problem), { status });
    })
  );
}

describe('JobDetail', () => {
  it("shows the API's sentence for a ref addressed to another ledger, with nothing to retry", async () => {
    const detail = `${jobRef} is addressed to ledger 'zz', and this database is ledger 'eu'.`;
    serve({ title: 'Invalid request.', status: 400, detail, reasonCode: 'ledger-mismatch' }, 400);
    render(JobDetailHarness, { jobRef: jobRef + '@zz' });

    expect(await screen.findByText(detail)).toBeTruthy();
    expect(screen.getByRole('heading', { level: 1, name: 'Job' })).toBeTruthy();
    // It reads as the not-found line does, not as an error to retry.
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(screen.queryByText('Update failed')).toBeNull();
    expect(screen.queryByText(/not found/)).toBeNull();
  });

  it('shows a malformed ref as a job not found', async () => {
    serve({ title: 'Invalid request.', status: 400, detail: 'jobRef is not a valid job ref.' }, 400);
    render(JobDetailHarness, { jobRef: 'not-a-ref' });

    expect(await screen.findByText('Job not-a-ref not found.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  it('asks for the ref it was given as one path segment', async () => {
    serve({ title: 'Invalid request.', status: 400, detail: 'jobRef is not a valid job ref.' }, 400);
    render(JobDetailHarness, { jobRef: 'a/b?c' });

    expect(await screen.findByText('Job a/b?c not found.')).toBeTruthy();
    const paths = vi.mocked(fetch).mock.calls.map(([input]) => new URL(input as string | URL).pathname);
    expect(paths.some((path) => path.endsWith('/jobs/a%2Fb%3Fc/detail'))).toBe(true);
  });

  it('shows a missing job as not found, then what may have happened', async () => {
    const hint = 'The ref was minted at 2026-07-14T07:58:41.512Z.';
    serve({ title: 'Job not found.', status: 404, detail: hint }, 404);
    render(JobDetailHarness, { jobRef });

    expect(await screen.findByText(`Job ${jobRef} not found. ${hint}`)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });
});

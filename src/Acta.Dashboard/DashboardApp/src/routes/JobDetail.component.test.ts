import { fireEvent, render, screen, waitFor, within } from '@testing-library/svelte';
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

// The job's detail read answers what `read` gives at that moment, a restart answers `restart`, the signal "approval"
// answers `signal`, and capabilities answers an operator's.
function serveJob(
  read: () => { job?: object; explain?: object },
  restart: () => Response = () => new Response(null, { status: 404 }),
  signal: () => Response | Promise<Response> = () => new Response(null, { status: 404 })
) {
  const at = '2026-07-14T08:00:00Z';
  const page = { items: [], nextCursor: null, hasMore: false, pageSize: 50, totalCount: null };
  const answer = (path: string) => {
    if (path.endsWith('/capabilities')) return { controlsEnabled: true, provider: 'sqlite', schema: 'acta', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read', 'acta.control'] };
    if (!path.endsWith('/detail')) return page;
    const { job, explain } = read();
    return {
      job: { jobRef, jobName: 'send-invoice', jobNamespace: 'billing', kind: 'ordinary', status: 'failed', priority: 'normal', version: 3, executionNumber: 1, failureCount: 1, createdAtUtc: at, modifiedAtUtc: at, ...job },
      checkpoints: page,
      explain: { headline: 'Failed.', activeWait: null, lease: null, lastExecutedBy: null, steps: [], stepsHasMore: false, reason: null, nextActions: [], ...explain },
      lineage: null, schedules: [], schedulesTotal: 0, resultTypeName: null, workers: null
    };
  };
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const { pathname } = new URL(input as string | URL);
      if (pathname.endsWith('/restart')) return restart();
      if (pathname.endsWith('/signals/approval')) return signal();
      return new Response(JSON.stringify(answer(pathname)), { status: 200, headers: { 'Content-Type': 'application/json' } });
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

  // The page renders the controls twice, and each status offers the restart from one of them.
  it.each([
    ['failed', 'beside the state', '.focus-inline-actions'],
    ['cancelled', 'in the Actions menu', '.detail-actions']
  ])('names the failed step a restart of a %s job runs again, %s', async (status, _, place) => {
    const steps = [{ name: 'charge-card', status: 'failed', explanation: 'failed' }];
    serveJob(() => ({ job: { status }, explain: { steps } }));
    render(JobDetailHarness, { jobRef });

    const restart = await screen.findByRole('button', { name: 'Run again', hidden: true });
    expect(restart.closest(place)).toBeTruthy();
    await fireEvent.click(restart);

    expect(within(screen.getByRole('dialog', { hidden: true })).getByRole('note', { hidden: true }).textContent).toContain('"charge-card"');
  });

  it('keeps what a refused restart said beside the state once the signal control takes its place', async () => {
    let waiting = false;
    serveJob(
      () => (waiting
        ? { job: { status: 'suspended', version: 5 }, explain: { headline: 'Waiting for signal "approval".', activeWait: { kind: 'signal', name: 'approval' } } }
        : {}),
      () => {
        waiting = true;
        return new Response(JSON.stringify({ action: 'version-conflict', status: 'suspended', version: 5 }), { status: 409, headers: { 'Content-Type': 'application/json' } });
      }
    );
    render(JobDetailHarness, { jobRef });

    const state = await screen.findByRole('region', { name: 'Job status' });
    await fireEvent.click(await within(state).findByRole('button', { name: 'Run again' }));
    const dialog = screen.getByRole('dialog');
    await fireEvent.input(within(dialog).getByRole('textbox'), { target: { value: 'provider recovered' } });
    await fireEvent.click(within(dialog).getByRole('button', { name: 'Run again' }));

    expect(await within(state).findByRole('button', { name: 'Raise signal' })).toBeTruthy();
    expect(within(state).queryByRole('button', { name: 'Run again' })).toBeNull();
    const said = await within(state).findByRole('status');
    expect(said.textContent).toBe('Nothing was restarted: the job changed after this page read it (version conflict). The page shows it as it is now.');
    expect(said.classList.contains('warn')).toBe(true);
    // One outcome is one live region on the whole page.
    expect(screen.getAllByText(/^Nothing was restarted/)).toHaveLength(1);
  });

  it("keeps what a sent signal did beside the state once the job's own control takes the sender's place", async () => {
    let waiting = true;
    serveJob(
      () => (waiting
        ? { job: { status: 'suspended', version: 5 }, explain: { headline: 'Waiting for signal "approval".', activeWait: { kind: 'signal', name: 'approval' } } }
        : { job: { status: 'ready', version: 6 }, explain: { headline: 'Ready to run.' } }),
      undefined,
      () => {
        waiting = false;
        return new Response(JSON.stringify({ action: 'applied', status: 'ready' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
    );
    render(JobDetailHarness, { jobRef });

    const state = await screen.findByRole('region', { name: 'Job status' });
    await fireEvent.click(await within(state).findByRole('button', { name: 'Raise signal' }));
    await fireEvent.click(within(state).getByRole('button', { name: 'Send signal' }));

    expect(await within(state).findByRole('heading', { name: 'Ready to run.' })).toBeTruthy();
    expect(within(state).queryByRole('button', { name: 'Raise signal' })).toBeNull();
    const said = await within(state).findByRole('status');
    expect(said.textContent).toBe('Signal applied.');
    expect(said.classList.contains('ok')).toBe(true);
    // One outcome is one live region on the whole page.
    expect(screen.getAllByText('Signal applied.')).toHaveLength(1);
  });

  it('carries keyboard focus through the signal form beside the state: into the name, back to the opener on Cancel, to the state on Send', async () => {
    let waiting = true;
    serveJob(
      () => (waiting
        ? { job: { status: 'suspended', version: 5 }, explain: { headline: 'Waiting for signal "approval".', activeWait: { kind: 'signal', name: 'approval' } } }
        : { job: { status: 'ready', version: 6 }, explain: { headline: 'Ready to run.' } }),
      undefined,
      () => {
        waiting = false;
        return new Response(JSON.stringify({ action: 'applied', status: 'ready' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
    );
    render(JobDetailHarness, { jobRef });

    const state = await screen.findByRole('region', { name: 'Job status' });
    await fireEvent.click(await within(state).findByRole('button', { name: 'Raise signal' }));
    await waitFor(() => expect(document.activeElement).toBe(within(state).getByRole('textbox', { name: 'Signal name' })));

    await fireEvent.click(within(state).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(document.activeElement).toBe(within(state).getByRole('button', { name: 'Raise signal' })));

    await fireEvent.click(within(state).getByRole('button', { name: 'Raise signal' }));
    await fireEvent.click(await within(state).findByRole('button', { name: 'Send signal' }));
    // The page takes the sender away once the job left its wait; the state says what the signal did and holds the focus.
    expect(await within(state).findByRole('heading', { name: 'Ready to run.' })).toBeTruthy();
    expect(within(state).queryByRole('button', { name: 'Raise signal' })).toBeNull();
    expect(document.activeElement).toBe(state);
  });

  it('gives keyboard focus back to the signal opener in the Actions menu, which holds it while the send is under way', async () => {
    let answer: (response: Response) => void = () => {};
    serveJob(() => ({}), undefined, () => new Promise<Response>((resolve) => (answer = resolve)));
    render(JobDetailHarness, { jobRef });

    const opener = () => screen.getByRole('button', { name: 'Raise signal', hidden: true }) as HTMLButtonElement;
    const name = () => screen.queryByRole('textbox', { name: 'Signal name', hidden: true });
    const menu = (await screen.findByRole('button', { name: 'Raise signal', hidden: true })).closest('details.detail-actions') as HTMLDetailsElement;
    menu.open = true;
    await fireEvent.click(opener());
    await waitFor(() => expect(document.activeElement).toBe(name()));
    await fireEvent.input(name()!, { target: { value: 'approval' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Send signal', hidden: true }));

    await waitFor(() => expect(opener().getAttribute('aria-busy')).toBe('true'));
    expect(document.activeElement).toBe(opener());
    expect(opener().disabled).toBe(false);
    // Busy, it opens no second form over the send under way.
    await fireEvent.click(opener());
    expect(name()).toBeNull();

    answer(new Response(JSON.stringify({ action: 'applied', status: 'failed' }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    expect((await screen.findByRole('status')).textContent).toBe('Signal applied.');
    await waitFor(() => expect(opener().getAttribute('aria-busy')).toBe('false'));
    expect(menu.open).toBe(true);
    expect(document.activeElement).toBe(opener());
  });
});

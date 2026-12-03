import { fireEvent, render, screen, within } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import JobsListHarness from '../test/JobsListHarness.svelte';
import { setScope } from '../scope.ts';
import { routes } from '../routes.ts';
import { JOB_STATUSES } from '../format.ts';

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200 });
const paged = (items: unknown[]) => ({ items, nextCursor: null, hasMore: false, pageSize: 100, totalCount: items.length });

// A host that answers every list with nothing.
function stubEmptyHost() {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) =>
      new URL(input as string | URL).pathname.endsWith('/capabilities')
        ? json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] })
        : json(paged([]))
    )
  );
}

describe('JobsList', () => {
  it('offers every job status once, as a segment or in the picker beside them', () => {
    setScope('');
    location.hash = '#/jobs';
    stubEmptyHost();
    render(JobsListHarness);

    const segments = within(screen.getByRole('radiogroup', { name: 'Status' })).getAllByRole('radio').map((radio) => (radio as HTMLInputElement).value);
    const more = Array.from((screen.getByLabelText('More statuses') as HTMLSelectElement).options).map((option) => option.value);
    expect([segments[0], more[0]]).toEqual(['', '']);
    expect([...segments.slice(1), ...more.slice(1)].sort()).toEqual([...JOB_STATUSES].sort());
  });

  it('filters by a segment or by the picker, and never shows both chosen', async () => {
    setScope('');
    location.hash = '#/jobs';
    stubEmptyHost();
    render(JobsListHarness);
    const group = within(screen.getByRole('radiogroup', { name: 'Status' }));
    const chosen = () => group.getAllByRole('radio').filter((radio) => (radio as HTMLInputElement).checked).map((radio) => (radio as HTMLInputElement).value);
    const more = screen.getByLabelText('More statuses') as HTMLSelectElement;
    expect(chosen()).toEqual(['']);

    await fireEvent.click(group.getByLabelText('Failed'));
    await vi.waitFor(() => expect(location.hash).toBe('#/jobs?status=failed'));
    // The list has taken the address in once its Filters toggle counts the filter.
    await screen.findByRole('button', { name: 'Filters (1)' });
    expect(more.classList.contains('on')).toBe(false);

    await fireEvent.change(more, { target: { value: 'blocked' } });
    await vi.waitFor(() => expect(location.hash).toBe('#/jobs?status=blocked'));
    await vi.waitFor(() => expect(chosen()).toEqual([]));
    expect(more.classList.contains('on')).toBe(true);

    await fireEvent.change(more, { target: { value: '' } });
    await vi.waitFor(() => expect(chosen()).toEqual(['']));
    expect(location.hash).toBe('#/jobs');
  });

  it('filters by a name typed into the search box, and opens a job ref pasted into it', async () => {
    setScope('billing');
    location.hash = '#/jobs';
    stubEmptyHost();
    render(JobsListHarness);
    const search = screen.getByLabelText('Job name or job ref');

    await fireEvent.change(search, { target: { value: ' send-invoice ' } });
    await vi.waitFor(() => expect(location.hash).toBe('#/jobs?jobName=send-invoice'));

    const pasted = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a5@eu';
    await fireEvent.change(search, { target: { value: pasted } });
    expect(location.hash).toBe(routes.job(pasted, { namespace: 'billing' }));
    setScope('');
  });

  it('keeps the filters drawer shut for an address that carries filters, counts them on its toggle, and lists them once it is pressed', async () => {
    setScope('');
    location.hash = '#/jobs?status=failed&tags=env%3Aprod';
    stubEmptyHost();
    render(JobsListHarness);
    const chips = () => screen.queryAllByTitle(/^Remove the /).map((chip) => chip.textContent?.replace(/\s+/g, ' ').trim());

    const toggle = screen.getByRole('button', { name: 'Filters (2)' });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(screen.queryByLabelText('Tags')).toBeNull();
    expect(chips()).toEqual([]);

    await fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    expect((screen.getByLabelText('Tags') as HTMLInputElement).value).toBe('env:prod');
    expect(chips()).toEqual(['Status: failed', 'Tags: env:prod']);

    // A chip removes its own filter, and the count follows.
    await fireEvent.click(screen.getByTitle('Remove the Tags filter'));
    await screen.findByRole('button', { name: 'Filters (1)' });
    expect(location.hash).toBe('#/jobs?status=failed');
    expect(chips()).toEqual(['Status: failed']);

    await fireEvent.click(screen.getByRole('button', { name: 'Filters (1)' }));
    expect(screen.queryByLabelText('Tags')).toBeNull();
    expect(chips()).toEqual([]);
  });

  it('shows the list\'s query as SQL in a drawer that copies and closes', async () => {
    setScope('');
    location.hash = '#/jobs?status=failed';
    stubEmptyHost();
    render(JobsListHarness);
    expect(screen.queryByRole('region', { name: 'Operator view SQL' })).toBeNull();

    await fireEvent.click(screen.getByRole('button', { name: 'View SQL' }));
    const drawer = screen.getByRole('region', { name: 'Operator view SQL' });
    expect(drawer.querySelector('pre')?.textContent).toContain("status = 'failed'");
    expect(within(drawer).getByRole('button', { name: 'Copy SQL' })).toBeTruthy();
    await fireEvent.click(within(drawer).getByRole('button', { name: 'Close SQL' }));
    expect(screen.queryByRole('region', { name: 'Operator view SQL' })).toBeNull();
  });

  // Six attempts, all failed, with a restart after the third: the restart reset the count, which counts failures in a row.
  it('words a job\'s failure count as its consecutive failures', async () => {
    setScope('');
    location.hash = '#/jobs';
    const job = {
      jobRef: 'job_019f71ce69e07b85bf41fc7bf0562503',
      jobName: 'print-label',
      jobNamespace: 'billing',
      status: 'failed',
      tenantName: null,
      createdAtUtc: '2026-07-14T08:00:00Z',
      nextRunAtUtc: null,
      executionNumber: 6,
      failureCount: 3
    };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/jobs')) return json(paged([job]));
        return json(paged([]));
      })
    );

    const { container } = render(JobsListHarness);

    await vi.waitFor(() => expect(container.querySelector('td[data-label="Executions"]')?.textContent?.trim()).toBe('6 (3 consecutive failures)'));
  });

  it('links an addressed job by its whole address under its compact label', async () => {
    setScope('');
    location.hash = '#/jobs';
    const address = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu';
    const job = { jobRef: address, jobName: 'print-label', jobNamespace: 'billing', status: 'ready', tenantName: null, createdAtUtc: '2026-07-14T08:00:00Z', nextRunAtUtc: null, executionNumber: 0, failureCount: 0 };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/jobs')) return json(paged([job]));
        return json(paged([]));
      })
    );

    const { container } = render(JobsListHarness);

    const ref = await screen.findByRole('link', { name: address });
    expect(ref.getAttribute('href')).toBe(`#/jobs/${address}`);
    expect(ref.querySelector('.ref-tail')?.textContent).toBe('72c9e1a4');
    expect(container.querySelector('td[data-label="Job"] a')?.getAttribute('href')).toBe(`#/jobs/${address}`);
  });

  it('looks an idempotency key up in the scope picked while the namespaces load', async () => {
    location.hash = '#/jobs';
    let answerNamespaces = () => {};
    const namespacesAnswered = new Promise<void>((resolve) => (answerNamespaces = resolve));
    const lookups: URL[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/namespaces')) {
          await namespacesAnswered;
          return json(paged(['billing', 'shipping'].map((jobNamespace) => ({ jobNamespace, status: 'active', ownerTeam: null, description: null, deploymentVersion: null, version: 1 }))));
        }
        if (url.pathname.endsWith('/jobs/by-idempotency-key')) {
          lookups.push(url);
          return json({ jobRef: 'job_019f71ce69e07b85bf41fc7bf0562502' });
        }
        return json(paged([]));
      })
    );

    render(JobsListHarness);
    await fireEvent.click(screen.getByRole('button', { name: /^Filters/ }));
    const jump = screen.getByLabelText('Idempotency key');
    await fireEvent.input(jump, { target: { value: 'invoice-42' } });
    await fireEvent.keyDown(jump, { key: 'Enter' });
    setScope('billing');
    answerNamespaces();

    await vi.waitFor(() => expect(lookups.map((url) => url.searchParams.get('jobNamespace'))).toEqual(['billing']));
    expect(screen.queryByText('Select a namespace scope to look up an idempotency key.')).toBeNull();
  });

  it('looks an idempotency key up in a scope picked while a failing namespaces read is pending', async () => {
    // The scope store outlives a test; start unscoped, as the case needs.
    setScope('');
    location.hash = '#/jobs';
    let answerNamespaces = () => {};
    const namespacesAnswered = new Promise<void>((resolve) => (answerNamespaces = resolve));
    const lookups: URL[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/namespaces')) {
          await namespacesAnswered;
          return new Response(JSON.stringify({ title: 'The store is unavailable.' }), { status: 503 });
        }
        if (url.pathname.endsWith('/jobs/by-idempotency-key')) {
          lookups.push(url);
          return json({ jobRef: 'job_019f71ce69e07b85bf41fc7bf0562502' });
        }
        return json(paged([]));
      })
    );

    render(JobsListHarness);
    await fireEvent.click(screen.getByRole('button', { name: /^Filters/ }));
    const jump = screen.getByLabelText('Idempotency key');
    await fireEvent.input(jump, { target: { value: 'invoice-42' } });
    await fireEvent.keyDown(jump, { key: 'Enter' });
    setScope('billing');
    answerNamespaces();

    await vi.waitFor(() => expect(lookups.map((url) => url.searchParams.get('jobNamespace'))).toEqual(['billing']));
  });

  it('looks up whatever is typed as an idempotency key, a key with a job ref\'s shape too', async () => {
    setScope('billing');
    location.hash = '#/jobs';
    const found = 'job_019f71ce69e07b85bf41fc7bf0562502';
    const lookups: URL[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/jobs/by-idempotency-key')) {
          lookups.push(url);
          return json({ jobRef: found });
        }
        return json(paged([]));
      })
    );

    render(JobsListHarness);
    await fireEvent.click(screen.getByRole('button', { name: /^Filters/ }));
    const jump = screen.getByLabelText('Idempotency key');
    // A key that is a well-formed job ref is still a key here: a ref is pasted into the search box.
    const shaped = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a5';
    await fireEvent.input(jump, { target: { value: shaped } });
    await fireEvent.keyDown(jump, { key: 'Enter' });

    await vi.waitFor(() => expect(location.hash).toBe(routes.job(found, { namespace: 'billing' })));
    expect(lookups.map((url) => url.searchParams.get('idempotencyKey'))).toEqual([shaped]);
  });
});

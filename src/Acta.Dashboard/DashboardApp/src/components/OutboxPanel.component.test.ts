import { render, screen, waitFor, within } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import OutboxPanelHarness from '../test/OutboxPanelHarness.svelte';

const A = 'job_019f9b3509487d1b911f2020158384a1';
const B = 'job_019f9b3509487d1b911f2020158384b2';
const C = 'job_019f9b3509487d1b911f2020158384c3';

const source = { jobNamespace: 'billing', jobRef: A, lastTickAtUtc: '2026-12-20T10:00:00Z', backlog: 0, quarantineTotal: 2, isLocal: true };

// One row more than a command names.
const longQuarantine = Array.from({ length: 1001 }, (_, i) => 'job_' + String(i).padStart(32, '0'));
const longSource = { ...source, quarantineTotal: longQuarantine.length };

// The source's quarantine as the server holds it: a test changes it between the dialog's read and its confirm.
function stubFetch(quarantined: string[] | 'no relay here') {
  const commands: { verb: string | undefined; body: unknown }[] = [];
  const counts = { listReads: 0 };
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: URL | RequestInfo, init?: RequestInit) => {
      const url = new URL(String(input));
      if (url.pathname.endsWith('/capabilities')) {
        return new Response(
          JSON.stringify({ controlsEnabled: true, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read', 'acta.control', 'acta.admin'] }),
          { status: 200 }
        );
      }
      if (url.pathname.endsWith('/quarantined')) {
        counts.listReads++;
        // What a host answers once its relay registration is gone, while the page still shows the source as its own.
        if (quarantined === 'no relay here') {
          return new Response(JSON.stringify({ title: 'Outbox source not local', detail: 'This host runs no relay for billing.' }), { status: 409 });
        }
        // Pages of a hundred, the cursor the offset of the next.
        const start = Number(url.searchParams.get('cursor') ?? 0);
        const items = quarantined.slice(start, start + 100).map((jobRef) => ({ jobRef }));
        const hasMore = start + 100 < quarantined.length;
        return new Response(JSON.stringify({ items, nextCursor: hasMore ? String(start + 100) : null, hasMore, pageSize: 100, totalCount: null }), { status: 200 });
      }
      commands.push({ verb: url.pathname.split('/').pop(), body: JSON.parse(String(init?.body)) });
      return new Response(JSON.stringify({ action: 'accepted', pendingSinceUtc: null }), { status: 202 });
    })
  );
  return { commands, counts };
}

afterEach(() => vi.unstubAllGlobals());

describe('OutboxPanel', () => {
  it('discards the rows listed as its dialog opened, and none quarantined after', async () => {
    const quarantined = [A, B];
    const { commands } = stubFetch(quarantined);
    render(OutboxPanelHarness, { sources: [source] });

    await userEvent.click(await screen.findByRole('button', { name: 'Discard' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('The next relay pass deletes these 2 quarantined rows of billing');
    expect(dialog.textContent).toContain('keeps the count and up to ten of the refs');

    quarantined.push(C);
    await userEvent.type(within(dialog).getByLabelText(/to confirm/), 'billing');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Discard 2 quarantined rows' }));

    await screen.findByText('Outbox discard accepted; the next relay pass applies it.');
    expect(commands).toEqual([{ verb: 'discard', body: { jobRefs: [A, B], reasonMessage: null } }]);
  });

  it('names the rows quarantined now, where the count on the row is the same and the rows are not', async () => {
    // The row still counts two, but A has left the quarantine and C has entered it since the relay's last tick.
    const { commands } = stubFetch([B, C]);
    render(OutboxPanelHarness, { sources: [source] });

    await userEvent.click(await screen.findByRole('button', { name: 'Requeue' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Requeue 2 quarantined rows' }));

    await screen.findByText('Outbox requeue accepted; the next relay pass applies it.');
    expect(commands).toEqual([{ verb: 'requeue', body: { jobRefs: [B, C], reasonMessage: null } }]);
  });

  it('opens no dialog once nothing is quarantined', async () => {
    const { commands } = stubFetch([]);
    render(OutboxPanelHarness, { sources: [source] });

    await userEvent.click(await screen.findByRole('button', { name: 'Discard' }));

    await screen.findByText('No row of billing is quarantined now.');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(commands).toEqual([]);
  });

  it('says why and opens no dialog when the rows cannot be read', async () => {
    const { commands } = stubFetch('no relay here');
    render(OutboxPanelHarness, { sources: [source] });

    await userEvent.click(await screen.findByRole('button', { name: 'Discard' }));

    await waitFor(() => expect(screen.getByRole('status').textContent).toMatch(/no relay for billing/));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(commands).toEqual([]);
  });

  it('names every row of a quarantine of exactly a thousand, with nothing left over', async () => {
    const { commands } = stubFetch(longQuarantine.slice(0, 1000));
    render(OutboxPanelHarness, { sources: [{ ...source, quarantineTotal: 1000 }] });

    await userEvent.click(await screen.findByRole('button', { name: 'Requeue' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).not.toMatch(/too many|More are quarantined/);
    await userEvent.click(within(dialog).getByRole('button', { name: /^Requeue 1,?000 quarantined rows$/ }));

    await waitFor(() => expect(commands).toHaveLength(1));
    expect((commands[0].body as { jobRefs: string[] }).jobRefs).toHaveLength(1000);
  });

  it('discards the first thousand of a longer quarantine and says more remain', async () => {
    const { commands } = stubFetch(longQuarantine);
    render(OutboxPanelHarness, { sources: [longSource] });

    await userEvent.click(await screen.findByRole('button', { name: 'Discard' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toMatch(/deletes the first 1,?000 quarantined rows of billing, by job ref, from the producer/);
    expect(dialog.textContent).toContain('More are quarantined: discard again for the rest.');
    await userEvent.type(within(dialog).getByLabelText(/to confirm/), 'billing');
    await userEvent.click(within(dialog).getByRole('button', { name: /^Discard 1,?000 quarantined rows$/ }));

    await waitFor(() => expect(commands).toHaveLength(1));
    expect((commands[0].body as { jobRefs: string[] }).jobRefs).toEqual(longQuarantine.slice(0, 1000));
  });

  it('requeues a quarantine too long to name as every row, and says so', async () => {
    const { commands } = stubFetch(longQuarantine);
    render(OutboxPanelHarness, { sources: [longSource] });

    await userEvent.click(await screen.findByRole('button', { name: 'Requeue' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toMatch(/More than 1,?000 quarantined rows of billing are too many to name in one command\./);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Requeue all' }));

    await waitFor(() => expect(commands).toEqual([{ verb: 'requeue', body: { reasonMessage: null } }]));
  });

  it('offers no discard for a source this host cannot list, and its requeue says it takes every row', async () => {
    const { commands, counts } = stubFetch([A, B]);
    render(OutboxPanelHarness, { sources: [{ ...source, isLocal: false }] });

    await userEvent.click(await screen.findByRole('button', { name: 'Requeue' }));
    const dialog = await screen.findByRole('dialog');
    expect(screen.queryByRole('button', { name: 'Discard' })).toBeNull();
    expect(screen.getByText(/Discard is offered on a host that runs the namespace's relay/)).toBeTruthy();
    expect(dialog.textContent).toContain('The next relay pass returns every row quarantined at that moment to pending');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Requeue all' }));

    await waitFor(() => expect(commands).toEqual([{ verb: 'requeue', body: { reasonMessage: null } }]));
    expect(counts.listReads).toBe(0);
  });
});

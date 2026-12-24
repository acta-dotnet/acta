import { render, screen, waitFor, within } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import type { JobExplanation } from '../routes/job-detail/types.ts';
import JobControlsHarness from '../test/JobControlsHarness.svelte';

interface Sent {
  method: string | undefined;
  url: string;
  body: unknown;
}

// Capabilities answers an operator's; every other request is kept and answered with `answer` at `status`.
function serve(answer: Record<string, unknown>, status: number): Sent[] {
  const requests: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: URL | RequestInfo, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith('/api/v1/capabilities')) {
        return new Response(JSON.stringify({ controlsEnabled: true, provider: 'sqlite', schema: 'acta', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read', 'acta.control'] }), { status: 200 });
      }
      requests.push({ method: init?.method, url, body: JSON.parse(String(init?.body)) });
      return new Response(JSON.stringify(answer), { status, headers: { 'Content-Type': 'application/json' } });
    })
  );
  return requests;
}

const action = 'Cancel remaining descendants';
const cancelled = { status: 'cancelled', version: 7, descendantsMayRemain: true };
const restarted = { status: 'ready', version: 9, descendantsMayRemain: true };
// The cancel route, with the version the page showed when the confirmation opened.
const cancelAtVersionSeven = { method: 'POST', url: expect.stringMatching(/\/api\/v1\/jobs\/job_test\/cancel$/), body: { expectedVersion: 7, reasonMessage: null } };

// Presses the action and returns its button with the confirmation it opened.
async function open(user: ReturnType<typeof userEvent.setup>): Promise<{ pressed: HTMLElement; dialog: HTMLElement }> {
  const pressed = await screen.findByRole('button', { name: action });
  await user.click(pressed);
  return { pressed, dialog: screen.getByRole('dialog') };
}

describe('JobControls on a cancelled job', () => {
  it('cancels the remaining descendants at the version the page read, asks for no reason, and reads already-in-state as done', async () => {
    const requests = serve({ action: 'already-in-state', status: 'cancelled', version: 7 }, 200);
    const onChanged = vi.fn();
    const user = userEvent.setup();
    render(JobControlsHarness, { ...cancelled, onChanged });

    const { dialog } = await open(user);
    // Nothing typed here would be recorded.
    expect(within(dialog).queryByRole('textbox')).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: action }));

    const said = await screen.findByRole('status');
    expect(said.textContent).toBe('Remaining descendants cancelled.');
    expect(said.classList.contains('ok')).toBe(true);
    expect(requests).toEqual([cancelAtVersionSeven]);
    expect(onChanged).toHaveBeenCalledOnce();
  });

  it('cancels nothing on a job that changed since the page read it, says so, has the page read it again, and takes the pressed button away', async () => {
    const requests = serve({ action: 'version-conflict', status: 'ready', version: 9 }, 409);
    const onChanged = vi.fn();
    const user = userEvent.setup();
    const { rerender } = render(JobControlsHarness, { ...cancelled, onChanged });

    const { pressed, dialog } = await open(user);
    await user.click(within(dialog).getByRole('button', { name: action }));

    const said = await screen.findByRole('status');
    expect(said.textContent).toBe('Nothing was cancelled: the job changed after this page read it (version conflict).');
    expect(said.classList.contains('warn')).toBe(true);
    expect(requests).toEqual([cancelAtVersionSeven]);
    expect(onChanged).toHaveBeenCalledOnce();

    // The page's next read shows the job another operator restarted. Cancel job is another button, so the menu can
    // close over the one that was pressed, and what was said stays.
    await rerender({ ...restarted, onChanged });
    expect(screen.queryByRole('button', { name: action })).toBeNull();
    expect(pressed.isConnected).toBe(false);
    expect(screen.getByRole('button', { name: 'Cancel job' })).toBeTruthy();
    expect(screen.getByRole('status').textContent).toMatch(/^Nothing was cancelled/);
  });

  it('sends the version its confirmation opened on, though the page read the restarted job while it was open', async () => {
    const requests = serve({ action: 'version-conflict', status: 'ready', version: 9 }, 409);
    const user = userEvent.setup();
    const { rerender } = render(JobControlsHarness, cancelled);

    const { dialog } = await open(user);
    await rerender(restarted);
    await user.click(within(dialog).getByRole('button', { name: action }));

    await waitFor(() => expect(requests).toEqual([cancelAtVersionSeven]));
  });

  it('offers the action only on a cancelled job with a descendant that may remain', async () => {
    serve({}, 200);
    const { rerender } = render(JobControlsHarness, { ...cancelled, descendantsMayRemain: false });
    expect(await screen.findByRole('button', { name: 'Run again' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: action })).toBeNull();

    await rerender({ status: 'failed', version: 7, descendantsMayRemain: true });
    expect(screen.getByRole('button', { name: 'Run again' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: action })).toBeNull();
  });
});

describe('JobControls on a restart', () => {
  const explained = (statuses: Record<string, string>, stepsHasMore = false): JobExplanation => ({
    headline: '',
    activeWait: null,
    lease: null,
    lastExecutedBy: null,
    steps: Object.entries(statuses).map(([name, status]) => ({ name, status, explanation: '' })),
    stepsHasMore,
    reason: null,
    nextActions: []
  });
  const effects = 'This job may execute again. External side effects performed by an earlier attempt may be repeated.';
  const failed = 'Failed at-most-once steps will run again: "charge-card", "notify". Reconcile each one first.';
  const older = (checked: number) => `Steps older than the newest ${checked} were not checked: a failed at-most-once step among them will run again.`;
  const twoFailed = { 'reserve-stock': 'succeeded', 'charge-card': 'failed', refund: 'interrupted', notify: 'failed' };

  it.each([
    ['names each failed step', 'ordinary', explained(twoFailed), `${effects} ${failed}`],
    ['names each failed step on the Reset of a permanent job', 'permanent', explained(twoFailed), failed],
    ['says older steps were not checked, though no step it holds failed', 'ordinary', explained({ 'reserve-stock': 'succeeded' }, true), `${effects} ${older(1)}`],
    ['says both on a Reset', 'permanent', explained(twoFailed, true), `${failed} ${older(4)}`],
    ['adds nothing when no step failed and none is left out', 'ordinary', explained({ 'reserve-stock': 'succeeded' }), effects]
  ])('%s', async (_, kind, explanation, warning) => {
    serve({}, 200);
    const user = userEvent.setup();
    render(JobControlsHarness, { status: 'failed', version: 7, kind, explanation });

    await user.click(await screen.findByRole('button', { name: kind === 'permanent' ? 'Reset' : 'Run again' }));

    expect(within(screen.getByRole('dialog')).getByRole('note').textContent).toBe(warning);
  });

  it('keeps the notice off the confirmation of a cancel', async () => {
    serve({}, 200);
    const user = userEvent.setup();
    render(JobControlsHarness, { status: 'ready', version: 7, explanation: explained(twoFailed, true) });

    await user.click(await screen.findByRole('button', { name: 'Cancel job' }));

    expect(within(screen.getByRole('dialog')).queryByRole('note')).toBeNull();
  });

  // Each kind's button on the page, then on the confirmation it opens.
  const buttons = [
    ['Run again of an ordinary job', 'ordinary', 'Run again', 'Run again'],
    ['Reset of a permanent job', 'permanent', 'Reset', 'Reset permanent job']
  ];
  // The restart route, with the version the page showed when the confirmation opened.
  const restartAtVersionSeven = { method: 'POST', url: expect.stringMatching(/\/api\/v1\/jobs\/job_test\/restart$/), body: { expectedVersion: 7, reasonMessage: 'provider recovered' } };

  it.each(buttons)('sends the %s with the version its confirmation opened on, though the page read a newer one while it was open', async (_, kind, button, confirm) => {
    const requests = serve({ action: 'version-conflict', status: 'failed', version: 9 }, 409);
    const user = userEvent.setup();
    const { rerender } = render(JobControlsHarness, { status: 'failed', version: 7, kind });

    await user.click(await screen.findByRole('button', { name: button }));
    await rerender({ status: 'failed', version: 9, kind });
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByRole('textbox'), 'provider recovered');
    await user.click(within(dialog).getByRole('button', { name: confirm }));

    await waitFor(() => expect(requests).toEqual([restartAtVersionSeven]));
  });

  it.each(buttons)('says the %s restarted nothing on a job that changed since the page read it, and has the page read it again', async (_, kind, button, confirm) => {
    serve({ action: 'version-conflict', status: 'failed', version: 9 }, 409);
    const onChanged = vi.fn();
    const user = userEvent.setup();
    render(JobControlsHarness, { status: 'failed', version: 7, kind, onChanged });

    await user.click(await screen.findByRole('button', { name: button }));
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByRole('textbox'), 'provider recovered');
    await user.click(within(dialog).getByRole('button', { name: confirm }));

    const said = await screen.findByRole('status');
    expect(said.textContent).toBe('Nothing was restarted: the job changed after this page read it (version conflict). The page shows it as it is now.');
    expect(said.classList.contains('warn')).toBe(true);
    expect(onChanged).toHaveBeenCalledOnce();
  });
});

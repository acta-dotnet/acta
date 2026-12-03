import { render, screen } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { livePaused } from '../polling.ts';
import { online } from '../api.ts';
import FreshnessIndicator from './FreshnessIndicator.svelte';

describe('FreshnessIndicator', () => {
  afterEach(() => {
    vi.useRealTimers();
    livePaused.set(false);
    online.set(true);
  });

  it('shows the paused state as a hollow dot beside its word', () => {
    livePaused.set(true);
    const { container } = render(FreshnessIndicator, { dataUpdatedAt: Date.now() });

    expect(screen.getByText('Paused')).toBeTruthy();
    expect(container.querySelector('.freshness-status:not(.bad) .freshness-mark')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Resume live updates' }) as HTMLButtonElement).ariaPressed).toBe('true');
  });

  it('shows an update error as a dot in the failure colour beside its words', () => {
    const { container } = render(FreshnessIndicator, { dataUpdatedAt: Date.now(), isError: true });

    expect(screen.getByText('Update failed')).toBeTruthy();
    expect(container.querySelector('.freshness-status.bad .freshness-mark')).toBeTruthy();
  });

  it('shows no status for a healthy poll: reload and pause alone, with the exact time for a screen reader', () => {
    const waiting = render(FreshnessIndicator).container;
    expect(waiting.querySelector('.freshness-status')).toBeNull();

    const live = render(FreshnessIndicator, { dataUpdatedAt: Date.now() }).container;
    expect(live.querySelector('.freshness-status')).toBeNull();
    expect(Array.from(live.querySelector('.freshness')!.children).filter((child) => !child.classList.contains('sr-only')).map((child) => child.getAttribute('aria-label')))
      .toEqual(['Refresh now', 'Pause live updates']);
    expect(live.querySelector('.sr-only')?.textContent).toMatch(/^Updated /);
  });

  it('turns reload while a read is in flight', async () => {
    const { rerender } = render(FreshnessIndicator, { dataUpdatedAt: Date.now() });
    const reload = screen.getByRole('button', { name: 'Refresh now' });
    expect(reload.classList.contains('spinning')).toBe(false);

    await rerender({ isFetching: true });
    expect(reload.classList.contains('spinning')).toBe(true);
    await rerender({ isFetching: false });
    expect(reload.classList.contains('spinning')).toBe(false);
  });

  it('is its words and reload alone on a view that does not refresh itself', () => {
    const { container } = render(FreshnessIndicator, { dataUpdatedAt: Date.now(), polling: false });

    expect(screen.getByText('Updated just now')).toBeTruthy();
    expect(container.querySelector('.freshness-mark')).toBeNull();
    expect(container.querySelector('.freshness-status')?.getAttribute('title')).toMatch(/^Updated /);
    expect(screen.getAllByRole('button').map((button) => button.getAttribute('aria-label'))).toEqual(['Refresh now']);
  });

  it('calls the manual refresh callback', async () => {
    const user = userEvent.setup();
    const onRefresh = vi.fn();
    render(FreshnessIndicator, { onRefresh });

    await user.click(screen.getByRole('button', { name: 'Refresh now' }));
    expect(onRefresh).toHaveBeenCalledOnce();
  });

  it('announces connection transitions without making the visual timestamp a live region', async () => {
    render(FreshnessIndicator, { dataUpdatedAt: Date.now() });
    expect(screen.queryByRole('status')).toBeNull();

    online.set(false);
    expect(await screen.findByText('Backend connection lost.')).toBeTruthy();
    online.set(true);
    expect(await screen.findByText('Reconnected.')).toBeTruthy();
  });

  it('states the age of a view that does not refresh itself to the minute', async () => {
    vi.useFakeTimers();
    vi.setSystemTime('2026-07-15T10:00:00Z');
    render(FreshnessIndicator, { dataUpdatedAt: Date.now(), polling: false });

    expect(screen.getByText('Updated just now')).toBeTruthy();
    await vi.advanceTimersByTimeAsync(30_000);
    expect(screen.getByText('Updated just now')).toBeTruthy();
    await vi.advanceTimersByTimeAsync(90_000);
    expect(screen.getByText('Updated 2m ago')).toBeTruthy();
  });
});

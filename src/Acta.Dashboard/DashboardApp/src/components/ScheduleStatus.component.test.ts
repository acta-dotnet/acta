import { render, screen } from '@testing-library/svelte';
import { tick } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { resetAppearance, setTimestamps } from '../theme/appearance.ts';
import ScheduleStatus from './ScheduleStatus.svelte';

afterEach(() => {
  vi.useRealTimers();
  resetAppearance();
});

describe('ScheduleStatus', () => {
  it('advances the relative label after a timed pause expires', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-07-14T12:00:00Z'));
    render(ScheduleStatus, { status: 'paused', pausedUntilUtc: '2026-07-14T12:00:01Z' });

    expect(screen.getByText('resumes in 1s')).toBeTruthy();
    // One line, with a space between the badge and what follows it.
    expect(document.body.textContent).toContain('paused resumes in 1s');

    await vi.advanceTimersByTimeAsync(2_000);

    expect(screen.getByText('resumes 1s ago')).toBeTruthy();
  });

  it('writes the release instant out once Timestamps says so, under a mounted status', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-07-14T12:00:00Z'));
    render(ScheduleStatus, { status: 'paused', pausedUntilUtc: '2026-07-14T12:00:01Z' });
    expect(screen.getByText('resumes in 1s')).toBeTruthy();

    setTimestamps('utc');
    await tick();

    expect(screen.getByText('resumes 2026-07-14 12:00:01Z')).toBeTruthy();
  });
});

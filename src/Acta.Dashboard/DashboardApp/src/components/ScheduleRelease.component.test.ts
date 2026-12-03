import { render } from '@testing-library/svelte';
import { tick } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { resetAppearance, setTimestamps } from '../theme/appearance.ts';
import ScheduleRelease from './ScheduleRelease.svelte';

// The words on the line, the time's card left out.
const line = () => document.querySelector('.release')!.querySelector('.dim')!.textContent + ' ' + document.querySelector('.release button')!.firstChild!.textContent!.trim();

afterEach(() => {
  vi.useRealTimers();
  resetAppearance();
});

describe('ScheduleRelease', () => {
  it('counts a timed pause down by the second, and on past its release', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-07-14T12:00:00Z'));
    render(ScheduleRelease, { pausedUntilUtc: '2026-07-14T12:00:01Z' });

    expect(line()).toBe('resumes in 1s');

    await vi.advanceTimersByTimeAsync(2_000);

    expect(line()).toBe('resumes 1s ago');
  });

  it('writes the release instant out once Timestamps says so, while it is shown', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-07-14T12:00:00Z'));
    render(ScheduleRelease, { pausedUntilUtc: '2026-07-14T12:00:01Z' });
    expect(line()).toBe('resumes in 1s');

    setTimestamps('utc');
    await tick();

    expect(line()).toBe('resumes 2026-07-14 12:00:01Z');
  });

  it('says a pause with no release lasts until someone resumes it', () => {
    render(ScheduleRelease, { pausedUntilUtc: null });

    expect(document.querySelector('.release')!.textContent!.trim()).toBe('until resumed');
    expect(document.querySelector('.release button')).toBeNull();
  });
});

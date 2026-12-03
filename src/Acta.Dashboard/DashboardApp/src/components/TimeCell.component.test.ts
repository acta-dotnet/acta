import { render, screen } from '@testing-library/svelte';
import { tick } from 'svelte';
import { afterEach, describe, expect, it } from 'vitest';
import { displayFormatter } from '../format.ts';
import { resetAppearance, setTimestamps } from '../theme/appearance.ts';
import TimeCell from './TimeCell.svelte';

describe('TimeCell', () => {
  afterEach(() => resetAppearance());

  it('shows relative time and makes the exact timestamp inspectable', () => {
    const iso = '2026-07-15T06:26:52Z';
    render(TimeCell, { value: iso });
    const button = screen.getByRole('button', { name: /Show exact date and time/ });
    expect(button.textContent).not.toContain('[');
    expect(button.getAttribute('popovertarget')).toBeTruthy();
    const card = document.getElementById(button.getAttribute('popovertarget')!)!;
    expect(card.textContent).toContain(displayFormatter.timestamp(iso));
    // The stored value, marked as the UTC it is.
    expect(card.textContent).toContain(`UTC ${iso}`);
  });

  it('writes the instant out once Timestamps says so, under a mounted cell, and keeps the distance in its card', async () => {
    const iso = '2026-07-15T06:26:52Z';
    render(TimeCell, { value: iso });
    const button = screen.getByRole('button', { name: /Show exact date and time/ });
    expect(button.textContent).toMatch(/ ago$/);

    setTimestamps('utc');
    await tick();
    expect(button.textContent).toBe('2026-07-15 06:26:52Z');
    expect(button.getAttribute('aria-label')).toBe('2026-07-15 06:26:52Z. Show exact date and time.');
    const card = document.getElementById(button.getAttribute('popovertarget')!)!;
    expect(card.textContent).toContain(displayFormatter.timestamp(iso));
    expect(card.textContent).toMatch(/ ago$/);

    setTimestamps('local');
    await tick();
    expect(button.textContent).toBe(displayFormatter.rowTimestamp(iso));
  });

  it('renders a dash for missing values', () => {
    render(TimeCell, { value: null });
    expect(screen.getByText('-')).toBeTruthy();
  });
});

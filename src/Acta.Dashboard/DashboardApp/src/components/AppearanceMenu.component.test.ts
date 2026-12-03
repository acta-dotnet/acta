import { fireEvent, render, screen } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { get } from 'svelte/store';
import { appearance, resetAppearance } from '../theme/appearance.ts';
import AppearanceMenu from './AppearanceMenu.svelte';

describe('AppearanceMenu', () => {
  beforeEach(() => resetAppearance());
  afterEach(() => resetAppearance());

  it('opens as a nonmodal dialog and focuses the selected theme', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);

    const trigger = screen.getByRole('button', { name: /^Appearance$/ });
    expect(trigger.getAttribute('aria-haspopup')).toBe('dialog');
    await user.click(trigger);

    const dialog = screen.getByRole('dialog', { name: 'Appearance' });
    expect(dialog.getAttribute('aria-modal')).toBe('false');
    // Nothing here states an OS preference, which Match OS shows as Graphite.
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Graphite Carbon dark' }));

    await user.click(screen.getByRole('radio', { name: /^Paper/ }));
    await user.keyboard('{Escape}');
    await user.click(trigger);
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: /^Paper/ }));
  });

  it('keeps the theme Match OS shows once that theme is chosen', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);
    await user.click(screen.getByRole('button', { name: /^Appearance$/ }));
    const matchOs = screen.getByRole<HTMLInputElement>('switch', { name: 'Match OS' });
    expect(matchOs.checked).toBe(true);

    await user.click(screen.getByRole('radio', { name: 'Graphite Carbon dark' }));
    expect(matchOs.checked).toBe(false);
    expect(get(appearance).theme).toBe('graphite');
  });

  it('follows the OS until a theme is picked, and switched off keeps the theme on screen', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);
    await user.click(screen.getByRole('button', { name: /^Appearance$/ }));
    const matchOs = screen.getByRole<HTMLInputElement>('switch', { name: 'Match OS' });
    expect(matchOs.checked).toBe(true);
    expect((screen.getByRole('radio', { name: 'Graphite Carbon dark' }) as HTMLInputElement).checked).toBe(true);

    await user.click(screen.getByRole('radio', { name: /^Paper/ }));
    expect(matchOs.checked).toBe(false);
    expect(document.documentElement.dataset.theme).toBe('paper');

    await user.click(matchOs);
    expect(get(appearance).theme).toBe('system');
    expect(document.documentElement.dataset.theme).toBe('graphite');

    await user.click(matchOs);
    expect(get(appearance).theme).toBe('graphite');
    expect(document.documentElement.dataset.theme).toBe('graphite');
  });

  it('changes every setting and restores all defaults atomically', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);
    await user.click(screen.getByRole('button', { name: /^Appearance$/ }));

    await user.click(screen.getByRole('radio', { name: /^Paper/ }));
    await user.click(screen.getByRole('radio', { name: 'Violet' }));
    await user.click(screen.getByRole('radio', { name: 'Large' }));
    await user.click(screen.getByRole('radio', { name: 'Compact' }));
    await user.click(screen.getByRole('radio', { name: 'UTC' }));
    expect(get(appearance).timestamps).toBe('utc');

    expect(document.documentElement.dataset).toMatchObject({
      theme: 'paper',
      accent: 'violet',
      textSize: 'large',
      tableDensity: 'compact',
    });

    await user.click(screen.getByRole('button', { name: 'Restore defaults' }));
    expect(document.documentElement.dataset).toMatchObject({
      theme: 'graphite',
      accent: 'emerald',
      textSize: 'default',
      tableDensity: 'comfortable',
    });
    expect(get(appearance).timestamps).toBe('relative');
  });

  it('closes on Escape and returns focus to the trigger', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);
    const trigger = screen.getByRole('button', { name: /^Appearance$/ });
    await user.click(trigger);

    await user.keyboard('{Escape}');

    expect(screen.queryByRole('dialog', { name: 'Appearance' })).toBeNull();
    expect(document.activeElement).toBe(trigger);
  });

  it('closes on an outside pointer without stealing focus', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);
    const trigger = screen.getByRole('button', { name: /^Appearance$/ });
    await user.click(trigger);

    const outside = document.createElement('button');
    outside.textContent = 'Another dashboard control';
    document.body.append(outside);
    outside.focus();
    await fireEvent.pointerDown(outside);

    expect(screen.queryByRole('dialog', { name: 'Appearance' })).toBeNull();
    expect(document.activeElement).toBe(outside);
    expect(document.activeElement).not.toBe(trigger);
    outside.remove();
  });
});

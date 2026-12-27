import { fireEvent, render, screen, waitFor, within } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { get } from 'svelte/store';
import { appearance, defaultAppearance, saveCustomTheme } from '../theme/appearance.ts';
import { importTheme } from '../theme/custom.ts';
import AppearanceMenu from './AppearanceMenu.svelte';

function custom(theme: Record<string, unknown>) {
  return importTheme(JSON.stringify(theme), get(appearance).customThemes);
}

function radioNames(group: string): (string | null)[] {
  return within(screen.getByRole('radiogroup', { name: group }))
    .getAllByRole('radio')
    .map((radio) => radio.closest('label')!.querySelector('.theme-name, .sr-only')!.textContent);
}

async function openMenu() {
  const user = userEvent.setup();
  render(AppearanceMenu);
  await user.click(screen.getByRole('button', { name: /^Appearance$/ }));
  return user;
}

describe('AppearanceMenu', () => {
  // The browser of these tests states no OS preference, whatever the test environment answers by itself.
  beforeEach(() => {
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    appearance.set(defaultAppearance());
  });
  afterEach(() => {
    appearance.set(defaultAppearance());
    vi.unstubAllGlobals();
  });

  it('opens as a nonmodal dialog and focuses the selected theme', async () => {
    const user = userEvent.setup();
    render(AppearanceMenu);

    const trigger = screen.getByRole('button', { name: /^Appearance$/ });
    expect(trigger.getAttribute('aria-haspopup')).toBe('dialog');
    await user.click(trigger);

    const dialog = screen.getByRole('dialog', { name: 'Appearance' });
    expect(dialog.getAttribute('aria-modal')).toBe('false');
    // Nothing here states an OS preference, so the page is on the first built-in theme.
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Black Peak' }));

    await user.click(screen.getByRole('radio', { name: 'Karst Stone' }));
    await user.keyboard('{Escape}');
    await user.click(trigger);
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Karst Stone' }));
  });

  it('lists the dark themes and then the light ones, a group\'s custom themes after its built-in ones and by name', async () => {
    saveCustomTheme(custom({ name: 'Zora', base: '#fdf6ee', accent: '#7a3b12' }));
    saveCustomTheme(custom({ name: 'nord 10', base: '#1c212b', accent: '#88c0d0' }));
    saveCustomTheme(custom({ name: 'Čaj', base: '#f2f5ec', accent: '#2f5d3a' }));
    saveCustomTheme(custom({ name: 'Nord 2', base: '#1c212b', accent: '#88c0d0' }));
    await openMenu();

    expect(radioNames('Theme')).toEqual([
      'Black Peak', 'Adriatic Sea', 'Wild Lake', 'Nord 2', 'nord 10',
      'Triglav Snow', 'Karst Stone', 'Soča River', 'Čaj', 'Zora',
    ]);
    // No theme is offered that follows the OS.
    expect(screen.queryByRole('switch')).toBeNull();
  });

  it('hands the stylesheet the chosen theme, and takes back what the next theme does not name', async () => {
    const user = await openMenu();
    const root = document.documentElement;

    await user.click(screen.getByRole('radio', { name: 'Karst Stone' }));
    expect(root.dataset).toMatchObject({ theme: 'kras', scheme: 'light', font: 'serif' });
    expect(root.style.colorScheme).toBe('light');
    expect(root.style.getPropertyValue('--t-base')).toBe('#f4eee2');
    expect(root.style.getPropertyValue('--t-accent')).toBe('#3b332b');
    expect(root.style.getPropertyValue('--t-radius')).toBe('6px');
    expect(root.style.getPropertyValue('--t-bad-bg')).toBe('#ecd6d2');
    expect(root.style.getPropertyValue('--t-held')).toBe('#52356f');
    expect(root.style.getPropertyValue('--t-cta')).toBe('');

    await user.click(screen.getByRole('radio', { name: 'Wild Lake' }));
    await user.click(screen.getByRole('radio', { name: 'Steel' }));
    expect(root.dataset).toMatchObject({ theme: 'korita', scheme: 'dark', font: 'sans' });
    expect(root.style.getPropertyValue('--t-ok')).toBe('#3ad4be');
    expect(root.style.getPropertyValue('--t-cta')).toBe('#cdd8d7');
    expect(root.style.getPropertyValue('--t-cta-ink')).toBe('#031113');
    for (const input of ['--t-bad-bg', '--t-held', '--t-warn', '--t-bad', '--t-run']) {
      expect(root.style.getPropertyValue(input), input).toBe('');
    }

    await user.click(screen.getByRole('radio', { name: 'Turquoise' }));
    expect(root.style.getPropertyValue('--t-accent')).toBe('#3ad4be');
    expect(root.style.getPropertyValue('--t-cta')).toBe('');
    expect(root.style.getPropertyValue('--t-cta-ink')).toBe('');
  });

  it('offers the accents of the theme on screen, and each theme keeps the one chosen for it', async () => {
    const user = await openMenu();
    const heading = () => screen.getByRole('radiogroup', { name: 'Accent' }).querySelector('.group-head')!.textContent!.trim();

    expect(radioNames('Accent')).toEqual(['Steel', 'Cobalt', 'Indigo', 'Violet', 'Copper']);
    expect(heading()).toBe('Accent Steel');
    await user.click(screen.getByRole('radio', { name: 'Violet' }));
    expect(heading()).toBe('Accent Violet');

    await user.click(screen.getByRole('radio', { name: 'Soča River' }));
    expect(radioNames('Accent')).toEqual(['Turquoise', 'Emerald', 'Charcoal']);
    expect((screen.getByRole('radio', { name: 'Turquoise' }) as HTMLInputElement).checked).toBe(true);
    await user.click(screen.getByRole('radio', { name: 'Emerald' }));

    await user.click(screen.getByRole('radio', { name: 'Black Peak' }));
    expect((screen.getByRole('radio', { name: 'Violet' }) as HTMLInputElement).checked).toBe(true);
    expect(get(appearance).accentByTheme).toEqual({ 'crna-prst': 3, soca: 1 });
  });

  it('keeps the accent row for a theme of one accent, and names no accent that is only a colour', async () => {
    saveCustomTheme(custom({ name: 'Nord', base: '#1c212b', accent: '#88c0d0' }));
    await openMenu();

    const group = screen.getByRole('radiogroup', { name: 'Accent' });
    expect(within(group).getAllByRole('radio')).toHaveLength(1);
    expect(within(group).getByRole<HTMLInputElement>('radio', { name: '#88c0d0' }).checked).toBe(true);
    expect(group.querySelector('.group-head')!.textContent!.trim()).toBe('Accent');
  });

  it('shows the first built-in theme for a stored id that names none', async () => {
    appearance.set({ ...defaultAppearance(), themeId: 'custom-9', accentByTheme: { 'crna-prst': 7 } });
    await openMenu();

    expect(document.documentElement.dataset.theme).toBe('crna-prst');
    expect((screen.getByRole('radio', { name: 'Black Peak' }) as HTMLInputElement).checked).toBe(true);
    // An accent the theme does not have shows its first.
    expect((screen.getByRole('radio', { name: 'Steel' }) as HTMLInputElement).checked).toBe(true);
  });

  it('changes every setting, and restores the defaults while keeping the custom themes', async () => {
    saveCustomTheme(custom({ name: 'Nord', base: '#1c212b', accent: '#88c0d0' }));
    const user = await openMenu();

    await user.click(screen.getByRole('radio', { name: 'Karst Stone' }));
    await user.click(screen.getByRole('radio', { name: 'Plum' }));
    await user.click(screen.getByRole('radio', { name: 'Large' }));
    await user.click(screen.getByRole('radio', { name: 'Compact' }));
    await user.click(screen.getByRole('radio', { name: 'UTC' }));
    expect(get(appearance).timestamps).toBe('utc');

    expect(document.documentElement.dataset).toMatchObject({
      theme: 'kras',
      textSize: 'large',
      tableDensity: 'compact',
    });
    expect(document.documentElement.style.getPropertyValue('--t-accent')).toBe('#674675');

    await user.click(screen.getByRole('button', { name: 'Restore defaults' }));
    expect(document.documentElement.dataset).toMatchObject({
      theme: 'crna-prst',
      textSize: 'default',
      tableDensity: 'comfortable',
    });
    expect(document.documentElement.style.getPropertyValue('--t-accent')).toBe('#cfd4de');
    expect(get(appearance).timestamps).toBe('relative');
    expect(get(appearance).customThemes.map((theme) => theme.name)).toEqual(['Nord']);
    expect(screen.getByRole('radio', { name: 'Nord' })).toBeTruthy();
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
  it('writes a new theme from the one on screen, and Save lists it and shows it', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('radio', { name: 'Wild Lake' }));
    await user.click(screen.getByRole('button', { name: 'New theme' }));

    // The editor stands where the list stood, under the group's name.
    expect(screen.queryByRole('radiogroup', { name: 'Theme' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Copy theme' })).toBeNull();
    const text = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'New theme' });
    expect(document.activeElement).toBe(text);
    // Selected whole, so a paste replaces it.
    expect([text.selectionStart, text.selectionEnd]).toEqual([0, text.value.length]);
    expect(JSON.parse(text.value)).toMatchObject({ name: 'Wild Lake 2', base: '#031113' });

    await user.paste('{"name":"Nord","base":"#1c212b","accents":["#88c0d0","#bf616a"]}');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    const nord = screen.getByRole<HTMLInputElement>('radio', { name: 'Nord' });
    expect(nord.checked).toBe(true);
    expect(document.activeElement).toBe(nord);
    expect(document.documentElement.dataset.theme).toBe('custom-1');
    expect(document.documentElement.style.getPropertyValue('--t-base')).toBe('#1c212b');
    expect(radioNames('Accent')).toEqual(['#88c0d0', '#bf616a']);
  });

  it('keeps a theme that cannot be read in the editor and says why, and Escape closes the editor alone', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('button', { name: 'New theme' }));
    const text = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'New theme' });
    await user.paste('{"name":"Broken","base":"blue","accent":"#88c0d0"}');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(screen.getByRole('alert').textContent).toBe('"base" must be a hex color such as #1c212b.');
    expect(text.getAttribute('aria-invalid')).toBe('true');
    expect(text.value).toContain('Broken');
    expect(get(appearance).customThemes).toEqual([]);

    await user.keyboard('{Escape}');
    expect(screen.getByRole('dialog', { name: 'Appearance' })).toBeTruthy();
    expect(screen.queryByRole('textbox')).toBeNull();
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Black Peak' }));
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog', { name: 'Appearance' })).toBeNull();
  });

  it('edits a custom theme under its own id, a rename included, and removes it', async () => {
    saveCustomTheme(custom({ name: 'Nord', base: '#1c212b', accents: ['#88c0d0', '#bf616a'] }));
    const user = await openMenu();
    // A built-in theme has neither button. A custom theme's two are in the Tab order while it is the one on screen.
    expect(screen.queryByRole('button', { name: 'Edit Wild Lake' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Edit Nord' }).tabIndex).toBe(0);
    await user.click(screen.getByRole('radio', { name: 'Wild Lake' }));
    expect(screen.getByRole('button', { name: 'Edit Nord' }).tabIndex).toBe(-1);
    expect(screen.getByRole('button', { name: 'Remove Nord' }).tabIndex).toBe(-1);

    await user.click(screen.getByRole('button', { name: 'Edit Nord' }));
    const text = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'Edit theme' });
    expect(JSON.parse(text.value)).toEqual({ name: 'Nord', base: '#1c212b', accents: ['#88c0d0', '#bf616a'] });
    await user.clear(text);
    await user.paste('{"name":"Nordic","base":"#20242e","accent":"#88c0d0"}');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(get(appearance).customThemes.map((theme) => [theme.id, theme.name, theme.base])).toEqual([['custom-1', 'Nordic', '#20242e']]);
    expect(document.documentElement.dataset.theme).toBe('custom-1');

    await user.click(screen.getByRole('button', { name: 'Remove Nordic' }));
    expect(get(appearance).customThemes).toEqual([]);
    expect(document.documentElement.dataset.theme).toBe('crna-prst');
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Black Peak' }));
  });

  it('copies the theme on screen as JSON', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('radio', { name: 'Karst Stone' }));
    await user.click(screen.getByRole('button', { name: 'Copy theme' }));

    expect(JSON.parse(await navigator.clipboard.readText())).toMatchObject({ name: 'Karst Stone', font: 'serif', radius: 6, base: '#f4eee2' });
    expect(screen.getByRole('button', { name: 'Copied theme' }).textContent).toBe('Copied');
  });

  it('loads a theme file into the editor, and refuses one too large to be a theme', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('button', { name: 'New theme' }));
    const text = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'New theme' });
    const draft = text.value;
    const picker = document.querySelector<HTMLInputElement>('input[type="file"]')!;

    await user.upload(picker, new File(['x'.repeat(64 * 1024 + 1)], 'backup.json', { type: 'application/json' }));
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('That file is too large to be a theme.'));
    expect(text.value).toBe(draft);

    await user.upload(picker, new File(['{"name":"From a file","base":"#101418","accent":"#7fd1c7"}'], 'theme.json', { type: 'application/json' }));
    await waitFor(() => expect(text.value).toContain('From a file'));
    expect(screen.queryByRole('alert')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(screen.getByRole<HTMLInputElement>('radio', { name: 'From a file' }).checked).toBe(true);
  });

  it('Restore defaults closes the editor', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('button', { name: 'New theme' }));
    await user.click(screen.getByRole('button', { name: 'Restore defaults' }));

    expect(screen.queryByRole('textbox')).toBeNull();
    expect(screen.getByRole('radiogroup', { name: 'Theme' })).toBeTruthy();
    // The keyboard was in the editor, so it goes to the theme on screen.
    expect(document.activeElement).toBe(screen.getByRole('radio', { name: 'Black Peak' }));
  });

  it('says so when a file cannot be read, and drops one still being read when its editor closes', async () => {
    const user = await openMenu();
    await user.click(screen.getByRole('button', { name: 'New theme' }));
    const picker = document.querySelector<HTMLInputElement>('input[type="file"]')!;

    const gone = new File(['{}'], 'gone.json', { type: 'application/json' });
    gone.text = () => Promise.reject(new Error('NotReadableError'));
    await user.upload(picker, gone);
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('That file could not be read.'));

    const slow = new File(['{}'], 'slow.json', { type: 'application/json' });
    let finish!: (json: string) => void;
    slow.text = () => new Promise<string>((resolve) => (finish = resolve));
    await user.upload(picker, slow);
    await user.keyboard('{Escape}');
    await user.click(screen.getByRole('button', { name: 'New theme' }));
    const draft = screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'New theme' }).value;
    finish('{"name":"Late","base":"#101418","accent":"#7fd1c7"}');
    await new Promise((resolve) => setTimeout(resolve));

    // The editor opened since is not the one the file was chosen in.
    expect(screen.getByRole<HTMLTextAreaElement>('textbox', { name: 'New theme' }).value).toBe(draft);
  });
});

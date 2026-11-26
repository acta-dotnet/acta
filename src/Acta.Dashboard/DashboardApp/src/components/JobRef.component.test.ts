import { render, screen, within } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import JobRef from './JobRef.svelte';

describe('JobRef', () => {
  it('shows the tag and the last 8 digits, and inspects the complete reference', () => {
    const value = 'job_019f71ce69e07b85bf41fc7bf0562501';
    const { container } = render(JobRef, { value });
    expect(container.querySelector('.ref-head')?.textContent).toBe('job');
    expect(container.querySelector('.ref-tail')?.textContent).toBe('f0562501');
    const button = container.querySelector('button.jobref');
    expect(button?.textContent).toBe(value);
    const popover = container.querySelector(`[id="${button?.getAttribute('popovertarget')}"]`);
    expect(popover?.getAttribute('popover')).toBe('auto');
    expect(popover?.textContent).toContain(value);
  });

  it('renders as a link that keeps the whole ref in its text and name', () => {
    const value = 'job_019f71ce69e07b85bf41fc7bf0562501';
    const { container } = render(JobRef, { value, href: '#/jobs/x' });
    const link = container.querySelector('a.jobref');
    expect(link?.getAttribute('href')).toBe('#/jobs/x');
    expect(link?.textContent).toBe(value);
    expect(link?.getAttribute('aria-label')).toBe(value);
    expect(container.querySelector('.ref-tail')?.textContent).toBe('f0562501');
  });

  it('labels an address as its bare ref, and names, inspects, and copies the whole address', async () => {
    const user = userEvent.setup();
    const value = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu';
    const { container } = render(JobRef, { value });
    // The label is the tag and the last 8 digits; the ledger name sits beside the hidden digits, out of the label.
    expect(container.querySelector('.ref-head')?.textContent).toBe('job');
    expect(container.querySelector('.ref-tail')?.textContent).toBe('72c9e1a4');
    expect(container.querySelector('.ref-ledger')?.textContent).toBe('@eu');
    const button = container.querySelector('button.jobref')!;
    expect(button.textContent).toBe(value);
    expect(button.getAttribute('aria-label')).toBe('Show full reference ' + value);
    const popover = container.querySelector(`[id="${button.getAttribute('popovertarget')}"]`) as HTMLElement;
    expect(popover.querySelector('.mono')?.textContent).toBe(value);

    // jsdom opens no popover, so the closed card's control is found among hidden ones.
    await user.click(within(popover).getByRole('button', { name: 'Copy full reference', hidden: true }));
    expect(await navigator.clipboard.readText()).toBe(value);
    await user.click(screen.getByRole('button', { name: 'Copy ref' }));
    expect(await navigator.clipboard.readText()).toBe(value);
  });

  it('links an address by its whole ref', () => {
    const value = 'wrk_019f9b3508007e4dbfd13d9d20bc81f4@eu';
    const { container } = render(JobRef, { value, href: '#/workers/x' });
    const link = container.querySelector('a.jobref');
    expect(link?.getAttribute('aria-label')).toBe(value);
    expect(link?.getAttribute('title')).toBe(value);
    expect(link?.textContent).toBe(value);
    expect(container.querySelector('.ref-tail')?.textContent).toBe('20bc81f4');
  });

  it('renders non-ref values unsplit', () => {
    const { container } = render(JobRef, { value: 'anvil/r-1/always-fails/49' });
    expect(container.querySelector('.ref-head')).toBeNull();
    expect(container.textContent).toContain('anvil/r-1/always-fails/49');
  });
});

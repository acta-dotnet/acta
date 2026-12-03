import { render, screen } from '@testing-library/svelte';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import ActiveFilters from './ActiveFilters.svelte';

const chipTexts = () => screen.getAllByTitle(/^Remove the /).map((chip) => chip.textContent?.replace(/\s+/g, ' ').trim());

describe('ActiveFilters', () => {
  it('lists a chip for each filter, removes one by its chip, and clears them all', async () => {
    const user = userEvent.setup();
    const removeStatus = vi.fn();
    const onClearAll = vi.fn();
    render(ActiveFilters, {
      chips: [
        { label: 'Status', value: 'Failed', onRemove: removeStatus },
        { label: 'Namespace', value: 'billing', onRemove: vi.fn() }
      ],
      onClearAll
    });

    expect(chipTexts()).toEqual(['Status: Failed', 'Namespace: billing']);
    expect(screen.queryByText('No filters active')).toBeNull();
    await user.click(screen.getByTitle('Remove the Status filter'));
    expect(removeStatus).toHaveBeenCalledOnce();
    await user.click(screen.getByRole('button', { name: 'Clear all' }));
    expect(onClearAll).toHaveBeenCalledOnce();
  });

  it('says that no filter is active, with nothing to clear and the link still to copy', () => {
    render(ActiveFilters, { chips: [], onClearAll: vi.fn() });

    expect(screen.getByText('No filters active')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Clear all' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Copy link' })).toBeTruthy();
  });
});

import { describe, expect, it } from 'vitest';
import { updateHashParams } from './router.ts';
import { createUrlFilters } from './urlFilters.ts';

describe('updateHashParams', () => {
  it('tells the hash listeners about a replace, and adds no history entry', () => {
    history.replaceState(null, '', '#/jobs?status=failed');
    const filters = createUrlFilters({ status: 'status' }, { status: '' });
    const seen: string[] = [];
    const stop = filters.subscribe((value) => seen.push(value.status));
    const entries = history.length;

    updateHashParams({ status: null });
    stop();

    expect(seen).toEqual(['failed', '']);
    expect(location.hash).toBe('#/jobs');
    expect(history.length).toBe(entries);
  });
});

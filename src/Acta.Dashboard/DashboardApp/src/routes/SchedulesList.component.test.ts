import { fireEvent, render, screen, within } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import { setScope } from '../scope';
import SchedulesListHarness from '../test/SchedulesListHarness.svelte';

const nextAt = '2026-07-14T09:00:00Z';

const rowItem = (scheduleName: string, origin: 'declared' | 'dynamic', tenantName: string | null) => ({
  jobNamespace: 'billing',
  jobName: 'send-digest',
  scheduleName,
  status: 'active',
  expressionKind: 'cron',
  expression: '0 9 * * *',
  availabilityCalendarName: null,
  timeZoneId: 'UTC',
  misfireStrategy: 'skip',
  nextOccurrenceAtUtc: nextAt,
  nextEvaluationAtUtc: nextAt,
  evaluationStatus: 'scheduled',
  pausedUntilUtc: null,
  origin,
  tenantName,
  hasInput: origin === 'dynamic'
});

const items = [
  rowItem('nightly', 'declared', null),
  rowItem('acme-daily', 'dynamic', 'acme')
];

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200 });

describe('SchedulesList', () => {
  it('shows origin badges, tenant links, and filters by origin', async () => {
    setScope('');
    location.hash = '#/schedules';
    const reads: URL[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: true, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/namespaces')) {
          return json({ items: [{ jobNamespace: 'billing' }], nextCursor: null, hasMore: false, pageSize: 50, totalCount: 1 });
        }
        reads.push(url);
        const origin = url.searchParams.get('origin');
        const filtered = items.filter((item) => !origin || item.origin === origin);
        return json({ items: filtered, nextCursor: null, hasMore: false, pageSize: 50, totalCount: filtered.length });
      })
    );

    render(SchedulesListHarness);
    await screen.findByRole('link', { name: 'acme-daily' });

    const dynamicRow = screen.getByRole('link', { name: 'acme-daily' }).closest('tr') as HTMLTableRowElement;
    expect(within(dynamicRow).getByText('dynamic')).toBeTruthy();
    expect(within(dynamicRow).getByRole('link', { name: 'acme' }).getAttribute('href')).toBe('#/tenants/acme?ns=billing');

    const declaredRow = screen.getByRole('link', { name: 'nightly' }).closest('tr') as HTMLTableRowElement;
    expect(within(declaredRow).getByText('declared')).toBeTruthy();

    await fireEvent.click(screen.getByRole('button', { name: /^Filters/ }));
    await fireEvent.change(screen.getByLabelText('Origin'), { target: { value: 'dynamic' } });
    await vi.waitFor(() => expect(reads.some((url) => url.searchParams.get('origin') === 'dynamic')).toBe(true));
    await vi.waitFor(() => expect(screen.queryByRole('link', { name: 'nightly' })).toBeNull());
    expect(screen.getByRole('button', { name: /Origin: dynamic/ })).toBeTruthy();
  });
});

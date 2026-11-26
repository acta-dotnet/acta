import { render, screen, within } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import EventsListHarness from '../test/EventsListHarness.svelte';
import { setScope } from '../scope.ts';
import type { EventItem } from '../api.ts';

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200 });
const paged = (items: unknown[]) => ({ items, nextCursor: null, hasMore: false, pageSize: 100, totalCount: null });

const alertRef = 'alr_019f9b3508007e4dbfd13d9d20bc81f4';
const jobAddress = 'job_0195c3e8a4f17d2e9b6a51c072c9e1a4@eu';

const event = (eventId: string, entity: string, entityId: string, subject: string | null): EventItem => ({
  eventId,
  eventCode: 'namespace.updated',
  createdAtUtc: '2026-07-14T08:00:00Z',
  jobNamespace: 'billing',
  entity,
  entityId,
  subject,
  jobName: null,
  jobRef: null,
  lineageRootJobRef: null,
  tenantName: null,
  workerRef: null,
  executionNumber: null,
  durationMs: null,
  message: null,
  actor: null,
  detailsText: null
});

describe('EventsList', () => {
  it('names each subject by its public identity, and one whose row is gone by its kind and id', async () => {
    setScope('');
    location.hash = '#/events';
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({ controlsEnabled: false, engineVersion: 'v', provider: 'sqlite', confirmationHeader: 'X-Acta-Control', permissions: ['acta.read'] });
        }
        if (url.pathname.endsWith('/events')) {
          return json(
            paged([
              event('9007199254740997', 'alert', '9007199254740996', alertRef),
              event('9007199254740995', 'definition', '12', 'billing/send-invoice'),
              event('9007199254740994', 'calendar', '7', 'billing/office-hours'),
              event('9007199254740993', 'tenant', '3', 'acme'),
              event('9007199254740992', 'job', '9007199254740993', null),
              event('9007199254740991', 'job', '9007199254740994', jobAddress)
            ])
          );
        }
        return json(paged([]));
      })
    );

    const { container } = render(EventsListHarness);

    await vi.waitFor(() => expect(container.querySelectorAll('tbody tr').length).toBe(6));
    const subjects = Array.from(container.querySelectorAll('td[data-label="Subject"]'));
    expect(screen.getByRole('link', { name: alertRef }).getAttribute('href')).toContain(`alerts/${alertRef}`);
    // A name or path opens in full in its card.
    expect(subjects.slice(1, 4).map((cell) => cell.querySelector('button.value-detail')?.textContent)).toEqual([
      'billing/send-invoice',
      'billing/office-hours',
      'acme'
    ]);
    expect(screen.getByRole('button', { name: 'billing/office-hours. Show full subject.' }).getAttribute('popovertarget')).toBeTruthy();
    expect(subjects[4].textContent?.trim()).toBe('job #9007199254740993');
    expect(subjects[4].querySelector('.dim')).not.toBeNull();
    // An addressed job links by the whole address under its compact label.
    const link = within(subjects[5] as HTMLElement).getByRole('link', { name: jobAddress });
    expect(link.getAttribute('href')).toBe(`#/jobs/${jobAddress}?ns=billing`);
    expect(link.querySelector('.ref-tail')?.textContent).toBe('72c9e1a4');
  });
});

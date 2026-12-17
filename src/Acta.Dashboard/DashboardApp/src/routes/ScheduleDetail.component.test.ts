import { fireEvent, render, screen } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import ScheduleDetailHarness from '../test/ScheduleDetailHarness.svelte';

const at = '2026-07-14T09:00:00Z';

const detailBody = (origin: 'declared' | 'dynamic') => ({
  jobNamespace: 'billing',
  jobName: 'send-digest',
  jobRef: null,
  scheduleName: origin === 'dynamic' ? 'acme-daily' : 'nightly',
  expressionKind: 'cron',
  expression: '0 9 * * *',
  timeZoneId: 'UTC',
  misfireStrategy: 'skip',
  nextOccurrenceAtUtc: at,
  nextEvaluationAtUtc: at,
  evaluationStatus: 'scheduled',
  status: 'active',
  pausedUntilUtc: null,
  createdAtUtc: at,
  modifiedAtUtc: at,
  version: 2,
  maxOutstanding: 1,
  outstandingCount: 0,
  fullBehavior: 'wait',
  scheduledDelivery: 'per-occurrence',
  expireAfterSeconds: null,
  expireAction: null,
  availabilityCalendarName: null,
  startAtUtc: null,
  endBeforeUtc: null,
  origin,
  tenantName: origin === 'dynamic' ? 'acme' : null,
  inputFormat: origin === 'dynamic' ? 'json' : null,
  inputText: origin === 'dynamic' ? '{"tag":"vip"}' : null
});

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });

describe('ScheduleDetail', () => {
  it('shows origin, tenant, read-only input, and Remove only for dynamic schedules', async () => {
    location.hash = '#/schedules/billing/send-digest/acme-daily';
    const calls: { method: string; url: string; headers: Headers }[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(input as string | URL);
        calls.push({ method: init?.method ?? 'GET', url: url.toString(), headers: new Headers(init?.headers) });
        if (url.pathname.endsWith('/capabilities')) {
          return json({
            controlsEnabled: true,
            engineVersion: 'v',
            provider: 'sqlite',
            confirmationHeader: 'X-Acta-Control',
            permissions: ['acta.read', 'acta.control']
          });
        }
        if (init?.method === 'DELETE') {
          return json({ action: 'applied', version: 2 });
        }
        if (url.pathname.endsWith('/events')) {
          return json({ items: [], nextCursor: null, hasMore: false, pageSize: 100, totalCount: null });
        }
        return json(detailBody('dynamic'));
      })
    );

    render(ScheduleDetailHarness, { props: { jobNamespace: 'billing', jobName: 'send-digest', scheduleName: 'acme-daily' } });

    await screen.findByText('Per-schedule JSON input');
    expect(screen.getAllByText('dynamic').length).toBeGreaterThanOrEqual(1);
    expect(screen.getByRole('link', { name: 'acme' }).getAttribute('href')).toBe('#/tenants/acme?ns=billing');
    expect(screen.getByRole('link', { name: 'Tenant acme' }).getAttribute('href')).toBe('#/tenants/acme?ns=billing');
    expect(screen.getByText(/"tag": "vip"/)).toBeTruthy();

    await fireEvent.click(screen.getByText('Actions'));
    await fireEvent.click(screen.getByRole('button', { name: 'Remove' }));
    const reasonBox = await screen.findByRole('textbox');
    await fireEvent.input(reasonBox, { target: { value: 'Customer offboarded' } });
    await fireEvent.click(screen.getByRole('button', { name: 'Remove schedule' }));

    await vi.waitFor(() => {
      const del = calls.find((c) => c.method === 'DELETE');
      expect(del).toBeTruthy();
      expect(del!.url).toContain('reasonMessage=Customer+offboarded');
      expect(del!.headers.get('X-Acta-Control')).toBe('true');
    });
    await vi.waitFor(() => expect(location.hash).toContain('#/schedules'));
  });

  it('hides Remove and Input for declared schedules', async () => {
    location.hash = '#/schedules/billing/send-digest/nightly';
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({
            controlsEnabled: true,
            engineVersion: 'v',
            provider: 'sqlite',
            confirmationHeader: 'X-Acta-Control',
            permissions: ['acta.read', 'acta.control']
          });
        }
        if (url.pathname.endsWith('/events')) {
          return json({ items: [], nextCursor: null, hasMore: false, pageSize: 100, totalCount: null });
        }
        return json(detailBody('declared'));
      })
    );

    render(ScheduleDetailHarness, { props: { jobNamespace: 'billing', jobName: 'send-digest', scheduleName: 'nightly' } });

    await screen.findAllByText('declared');
    expect(screen.queryByText('Per-schedule JSON input')).toBeNull();
    await fireEvent.click(screen.getByText('Actions'));
    expect(screen.queryByRole('button', { name: 'Remove' })).toBeNull();
  });

  const stubPaused = (origin: 'declared' | 'dynamic') =>
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = new URL(input as string | URL);
        if (url.pathname.endsWith('/capabilities')) {
          return json({
            controlsEnabled: true,
            engineVersion: 'v',
            provider: 'sqlite',
            confirmationHeader: 'X-Acta-Control',
            permissions: ['acta.read', 'acta.control']
          });
        }
        if (url.pathname.endsWith('/events')) {
          return json({ items: [], nextCursor: null, hasMore: false, pageSize: 100, totalCount: null });
        }
        return json({ ...detailBody(origin), status: 'paused' });
      })
    );

  it('offers a paused declared schedule Resume alone', async () => {
    location.hash = '#/schedules/billing/send-digest/nightly';
    stubPaused('declared');

    render(ScheduleDetailHarness, { props: { jobNamespace: 'billing', jobName: 'send-digest', scheduleName: 'nightly' } });

    await screen.findByRole('button', { name: 'Resume' });
    expect(screen.queryByRole('button', { name: 'Trigger now' })).toBeNull();
    expect(screen.queryByText('Actions')).toBeNull();
  });

  it('offers a paused dynamic schedule Resume and Remove, and no trigger', async () => {
    location.hash = '#/schedules/billing/send-digest/acme-daily';
    stubPaused('dynamic');

    render(ScheduleDetailHarness, { props: { jobNamespace: 'billing', jobName: 'send-digest', scheduleName: 'acme-daily' } });

    await screen.findByRole('button', { name: 'Resume' });
    await fireEvent.click(screen.getByText('Actions'));
    expect(screen.getByRole('button', { name: 'Remove' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Trigger now' })).toBeNull();
  });
});

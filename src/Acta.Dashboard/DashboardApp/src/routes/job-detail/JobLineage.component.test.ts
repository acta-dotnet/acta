import { fireEvent, render, screen, within } from '@testing-library/svelte';
import { describe, expect, it, vi } from 'vitest';
import JobLineageHarness from '../../test/JobLineageHarness.svelte';
import type { JobDetail, JobLineage, JobLineageNode } from './types.ts';

// On a named ledger the API hands out addresses, while a ref rebuilt from stored text is bare.
const parentRef = 'job_019f9b3509487d1b911f202072c9e1a3';
const childRef = 'job_019f9b3509487d1b911f202072c9e1a5';
const leafRef = 'job_019f9b3509487d1b911f202072c9e1a6';
const at = '2026-07-14T08:00:00Z';
const node = (jobRef: string, jobName: string, status: string): JobLineageNode => ({ jobRef, jobName, status, createdAtUtc: at, modifiedAtUtc: at });
const lineageOf = (job: JobLineageNode, ancestors: JobLineageNode[], children: JobLineageNode[]): JobLineage => ({
  ancestors, ancestorsHasMore: false, job, steps: [], stepsHasMore: false, activeWait: null, children, childrenHasMore: false
});
const row = (jobRef: string, jobName: string, status: string) => ({ jobRef, jobName, jobNamespace: 'billing', status }) as JobDetail;

describe('JobLineage', () => {
  it('matches an inspected bare ref to the addressed node it names, and opens a selected child\'s children beside it', async () => {
    // Inspecting scrolls the inspector into view, which jsdom does not implement.
    HTMLElement.prototype.scrollIntoView = () => {};
    const details: Record<string, unknown> = {
      [childRef]: {
        job: row(childRef + '@eu', 'typeset-pdf', 'suspended'),
        explain: null,
        lineage: lineageOf(node(childRef + '@eu', 'typeset-pdf', 'suspended'), [node(parentRef, 'publish-manuscript', 'suspended')], [node(leafRef + '@eu', 'render-chapter', 'executing')])
      },
      [leafRef]: { job: row(leafRef + '@eu', 'render-chapter', 'executing'), explain: null, lineage: lineageOf(node(leafRef + '@eu', 'render-chapter', 'executing'), [], []) }
    };
    const reads: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const path = new URL(String(input)).pathname.split('/api/v1/')[1];
        reads.push(path);
        return new Response(JSON.stringify(details[Object.keys(details).find((ref) => path.includes(ref))!]), { status: 200, headers: { 'Content-Type': 'application/json' } });
      })
    );
    const job = row(parentRef + '@eu', 'publish-manuscript', 'suspended');
    const { component } = render(JobLineageHarness, {
      job,
      lineage: lineageOf(node(job.jobRef, job.jobName, job.status), [], [{ ...node(childRef + '@eu', 'typeset-pdf', 'suspended'), hasChildren: true }])
    });

    const child = within(screen.getByRole('group', { name: 'Children' })).getByRole('button', { name: /^typeset-pdf/ });
    expect(child.querySelector('.child-ref')?.textContent).toBe('job…72c9e1a5');
    component.inspect(childRef);
    const inspector = await screen.findByRole('region', { name: 'Selected child' });
    expect(child.getAttribute('aria-pressed')).toBe('true');
    // What the inspector shows and links is the ref the API gave.
    expect(within(inspector).getByRole('link', { name: /Open job detail/ }).getAttribute('href')).toBe(`#/jobs/${childRef}@eu?ns=billing`);
    expect(reads).toEqual([`jobs/${childRef}/detail`]);

    // The child's own children stand in a column named for it, and this job's children stay.
    const opened = await screen.findByRole('group', { name: 'Children of typeset-pdf' });
    await fireEvent.click(within(opened).getByRole('button', { name: /^render-chapter/ }));
    expect(await within(inspector).findByRole('heading', { name: 'render-chapter' })).toBeTruthy();
    expect(child.getAttribute('aria-pressed')).toBe('true');

    // Closing the inspector steps back a generation; closing it again closes the column the first child opened.
    const close = () => fireEvent.click(within(inspector).getByRole('button', { name: 'Close child inspector' }));
    await close();
    expect(within(inspector).getByRole('heading').textContent).toBe('typeset-pdf');
    expect(screen.getByRole('group', { name: 'Children of typeset-pdf' })).toBeTruthy();
    await close();
    expect(screen.queryByRole('group', { name: 'Children of typeset-pdf' })).toBeNull();
    expect(screen.queryByRole('region', { name: 'Selected child' })).toBeNull();
  });

  it('says a child\'s state once: a sentence that only repeats the badge is left out, one that says more stays', async () => {
    HTMLElement.prototype.scrollIntoView = () => {};
    const headlines: Record<string, string> = { [childRef]: 'Succeeded.', [leafRef]: 'Succeeded after 1 failed execution.' };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const jobRef = new URL(String(input)).pathname.split('/jobs/')[1].split('/')[0];
        const detail = {
          job: row(jobRef, 'thumbnail', 'succeeded'),
          explain: { headline: headlines[jobRef], reason: null, activeWait: null },
          lineage: lineageOf(node(jobRef, 'thumbnail', 'succeeded'), [], [])
        };
        return new Response(JSON.stringify(detail), { status: 200, headers: { 'Content-Type': 'application/json' } });
      })
    );
    const job = row(parentRef, 'publish-manuscript', 'succeeded');
    const { component } = render(JobLineageHarness, {
      job,
      lineage: lineageOf(node(job.jobRef, job.jobName, job.status), [], [node(childRef, 'thumbnail', 'succeeded'), node(leafRef, 'poster', 'succeeded')])
    });

    component.inspect(childRef);
    const inspector = await screen.findByRole('region', { name: 'Selected child' });
    await within(inspector).findByRole('link', { name: /Open job detail/ });
    await vi.waitFor(() => expect(inspector.querySelector('[aria-busy], .state-loading')).toBeNull());
    expect(within(inspector).queryByText('Succeeded.')).toBeNull();
    expect(inspector.querySelector('.badge')?.textContent).toBe('succeeded');

    component.inspect(leafRef);
    expect(await within(inspector).findByText('Succeeded after 1 failed execution.')).toBeTruthy();
  });
});

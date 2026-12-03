<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { createQuery } from '@tanstack/svelte-query';
  import { api, ApiError, type JobDetailView } from '../../api.ts';
  import { keys } from '../../query.ts';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import StatusBadge from '../../components/StatusBadge.svelte';
  import StateView from '../../components/StateView.svelte';
  import Icon from '../../components/Icon.svelte';
  import JobRef from '../../components/JobRef.svelte';
  import Segmented from '../../components/Segmented.svelte';
  import LineageDiagram from './LineageDiagram.svelte';
  import LineageWaterfall from './LineageWaterfall.svelte';
  import type { JobLineage, JobDetail } from './types.ts';
  import { activeWaitLabel, childRollup } from './jobDetailState.ts';
  import { CLUSTER_FROM, LINEAGE_FILTERS, lineageProgress, lineageRows, type LineageFilter } from './lineageState.ts';
  import { lineageView, type LineageView } from './lineageView.ts';
  import { routes } from '../../routes.ts';
  import { sameRef } from '../../lib/refs.ts';

  // The lines drawn before "Show more": a diagram of them is still one glance.
  const LINE_LIMIT = 8;
  const views = [{ value: 'diagram', label: 'Diagram' }, { value: 'waterfall', label: 'Waterfall' }];
  const filters: [LineageFilter, string][] = [['all', 'All'], ['problems', 'Problems'], ['active', 'Active']];

  let { job, lineage = null }: { job: JobDetail; lineage?: JobLineage | null } = $props();
  const inspectorId = $props.id();
  // Refs compare by their bare identity: an address from the API and a bare ref from stored text name one job.
  let branchRef = $state<string | null>(null);
  let selectedRef = $state<string | null>(null);
  let filter = $state<LineageFilter>('all');
  let collapse = $state(true);
  let showAll = $state(false);
  let panel: HTMLElement;

  async function load(ref: string, signal: AbortSignal): Promise<JobDetailView | null> {
    try { return await api<JobDetailView>('jobs/' + ref + '/detail', {}, { signal }); }
    catch (error) {
      if (error instanceof ApiError && error.status === 404) return null;
      throw error;
    }
  }
  const branchQuery = createQuery(() => ({
    queryKey: keys.detail('jobs', branchRef ?? job.jobRef),
    queryFn: ({ signal }: { signal: AbortSignal }) => load(branchRef ?? job.jobRef, signal),
    enabled: !!branchRef && !sameRef(branchRef, job.jobRef)
  }));
  const selectedQuery = createQuery(() => ({
    queryKey: keys.detail('jobs', selectedRef ?? job.jobRef),
    queryFn: ({ signal }: { signal: AbortSignal }) => load(selectedRef ?? job.jobRef, signal),
    enabled: !!selectedRef
  }));

  let current = $derived(!branchRef || sameRef(branchRef, job.jobRef) ? lineage : branchQuery.data?.lineage ?? null);
  let currentJob = $derived(!branchRef || sameRef(branchRef, job.jobRef) ? job : branchQuery.data?.job ?? null);
  let children = $derived(current?.children ?? []);
  // A few children are all in view, so they get no filters; and a filter nobody can see filters nothing.
  let filtering = $derived(children.length > 4);
  let shownFilter = $derived(filtering ? filter : 'all');
  let lines = $derived(lineageRows(children, { filter: shownFilter, collapse, selectedRef, limit: showAll ? Infinity : LINE_LIMIT }));
  let rollup = $derived(childRollup(children));
  let selected = $derived(current?.children.find((child) => sameRef(child.jobRef, selectedRef)) ?? null);
  let selectedDetail = $derived(selectedQuery.data);
  // Ancestors run farthest first, so the branch's path below this job is everything after it. Past the
  // read's ancestor cap this job drops out of the list and the path starts at the nearest ones listed.
  let branchPath = $derived.by(() => {
    const ancestors = current?.ancestors ?? [];
    return ancestors.slice(ancestors.findIndex((node) => sameRef(node.jobRef, job.jobRef)) + 1);
  });
  let branchPathCut = $derived(!!current?.ancestors.length && !current.ancestors.some((node) => sameRef(node.jobRef, job.jobRef)));

  // A changed parent read, from a poll or a refresh, means its children may have moved on, so the inspected
  // child and the explored branch are read again with it. Structural sharing keeps an unchanged lineage the same
  // object, so a quiet poll costs nothing here.
  $effect(() => {
    void lineage;
    untrack(() => {
      if (selectedRef) void selectedQuery.refetch();
      if (branchRef) void branchQuery.refetch();
    });
  });

  export function inspect(ref: string): void {
    // The status panel names a child of this page's job; an explored branch that lacks it returns to this job.
    if (branchRef && !current?.children.some((child) => sameRef(child.jobRef, ref))) explore(job.jobRef);
    selectedRef = ref;
    void tick().then(() => document.getElementById(inspectorId)?.scrollIntoView({ block: 'nearest', behavior: 'instant' }));
  }
  // Asked for each one, the reader gets each one, past the line limit too. The line that was pressed is gone, so
  // the keyboard's place moves to the first of them.
  function expand(first: string): void {
    collapse = false;
    showAll = true;
    void tick().then(() => panel.querySelector<HTMLElement>(`[data-ref="${first}"]`)?.focus());
  }
  function explore(ref: string): void {
    branchRef = sameRef(ref, job.jobRef) ? null : ref;
    selectedRef = null;
    filter = 'all';
    showAll = false;
  }
</script>

<section class="panel focus-lineage" aria-labelledby="job-lineage-heading" id="job-lineage-evidence" bind:this={panel}>
  <div class="lineage-heading">
    <div><h2 id="job-lineage-heading">Lineage</h2><p class="dim">{children.length}{current?.childrenHasMore ? '+' : ''} direct child {children.length === 1 ? 'job' : 'jobs'}</p></div>
    <div class="lineage-rollup">{#each rollup as [status, count]}<span><StatusBadge {status} /> {count}</span>{/each}</div>
  </div>

  {#if children.length}
    <!-- The roll-up beside the heading says in words what the bar shows in shares. -->
    <div class="lineage-progress" aria-hidden="true">{#each lineageProgress(children) as segment (segment.tone)}<span class={segment.tone} style:flex-grow={segment.count}></span>{/each}</div>
  {/if}

  {#if branchRef}
    <nav class="lineage-path" aria-label="Lineage path">
      <button class="link-button" onclick={() => explore(job.jobRef)}>This job</button>
      {#if branchPathCut}<Icon name="chevron-right" /><span class="dim">…</span>{/if}
      {#each branchPath as ancestor (ancestor.jobRef)}
        <Icon name="chevron-right" /><button class="link-button" onclick={() => explore(ancestor.jobRef)}>{ancestor.jobName}</button>
      {/each}
      <Icon name="chevron-right" /><span>{currentJob?.jobName ?? 'Loading branch'}</span>
    </nav>
  {:else if lineage?.ancestors.length}
    <nav class="lineage-path" aria-label="Ancestor jobs">
      {#if lineage.ancestorsHasMore}<span class="dim">Earlier ancestors…</span>{/if}
      {#each lineage.ancestors as ancestor (ancestor.jobRef)}
        <a href={routes.job(ancestor.jobRef, { namespace: job.jobNamespace })} title={ancestor.jobRef}>{ancestor.jobName}</a><Icon name="chevron-right" />
      {/each}<span>This job</span>
    </nav>
  {/if}

  {#if branchRef && (branchQuery.isPending || branchQuery.error || !current)}
    <StateView loading={branchQuery.isPending} error={branchQuery.error?.message} emptyText="This job is no longer available." onRetry={() => branchQuery.refetch()} />
  {:else if current && currentJob && children.length}
    {@const view = { parent: current.job, parentLabel: branchRef ? currentJob.jobName : 'This job', rows: lines.rows, selectedRef, onSelect: inspect, onExpand: expand }}
    <div class="lineage-tools">
      <Segmented label="Lineage view" options={views} value={$lineageView} onChange={(chosen) => lineageView.set(chosen as LineageView)} />
      {#if filtering}
        <div class="lineage-filters" role="group" aria-label="Child job filters">
          {#each filters as [value, label] (value)}
            <button class="pill" aria-pressed={filter === value} onclick={() => { filter = value; showAll = false; }}>{label} ({children.filter(LINEAGE_FILTERS[value]).length})</button>
          {/each}
        </div>
      {/if}
      {#if shownFilter === 'all' && children.filter((child) => child.status === 'succeeded').length >= CLUSTER_FROM}
        <button class="pill" aria-pressed={collapse} onclick={() => (collapse = !collapse)}>Collapse succeeded</button>
      {/if}
    </div>
    {#if lines.rows.length === 0}<p class="dim">No children match this filter.</p>
    {:else if $lineageView === 'waterfall'}<LineageWaterfall {...view} />
    {:else}<LineageDiagram {...view} />{/if}
    {#if lines.hidden || (showAll && lines.rows.length > LINE_LIMIT)}<button class="link-button" onclick={() => (showAll = !showAll)}>{showAll ? 'Show fewer' : 'Show ' + lines.hidden + ' more'}</button>{/if}
    {#if current?.childrenHasMore}<p class="dim">Showing the first {children.length} children.{#if branchRef}{' '}<a href={routes.job(currentJob.jobRef, { namespace: job.jobNamespace })}>Open {currentJob.jobName}</a> for its own detail.{/if}</p>{/if}
    <p class="lineage-help dim">Select a child to inspect it. Explore its children without leaving this page.</p>
  {/if}

  {#if selected}
    <section class="lineage-inspector" id={inspectorId} aria-label="Selected child">
      <div class="lineage-heading"><h3>{selected.childName ?? selected.jobName}</h3><button class="icon-btn" title="Close child inspector" aria-label="Close child inspector" onclick={() => (selectedRef = null)}><Icon name="x" /></button></div>
      <div class="selected-identity"><StatusBadge status={selectedDetail?.job.status ?? selected.status} /><JobRef value={selected.jobRef} copy /><span class="dim">Updated <RelativeTime value={selected.modifiedAtUtc} /></span></div>
      {#if selectedQuery.isPending}<StateView loading={true} loadingText="Loading child details…" />
      {:else if selectedQuery.error}<StateView error={selectedQuery.error.message} onRetry={() => selectedQuery.refetch()} />
      {:else if selectedDetail}
        <p>{selectedDetail.explain?.reason ?? selectedDetail.explain?.headline ?? 'Open this job for its complete execution details.'}</p>
        {#if selectedDetail.explain?.activeWait}{@const wait = activeWaitLabel(selectedDetail.explain.activeWait.kind, selectedDetail.explain.activeWait.name, selectedDetail.explain.activeWait.childJobRef)}<p class="dim">Waiting on {wait.kind} <span class="mono">{wait.name}</span>{#if selectedDetail.explain.activeWait.dueAtUtc}{' · due '}<RelativeTime value={selectedDetail.explain.activeWait.dueAtUtc} />{/if}</p>{/if}
      {:else}<p class="dim">This job is no longer available. Its recorded lineage is shown above.</p>{/if}
      <div class="control-row">
        {#if selectedDetail?.lineage?.children.length}<button onclick={() => explore(selected!.jobRef)}>{selectedDetail.lineage.children.length}{selectedDetail.lineage.childrenHasMore ? '+' : ''} {selectedDetail.lineage.children.length === 1 && !selectedDetail.lineage.childrenHasMore ? 'child' : 'children'}<Icon name="chevron-right" /></button>{/if}
        <a class="lineage-open" href={routes.job(selected.jobRef, { namespace: job.jobNamespace })}>Open job detail<Icon name="chevron-right" /></a>
      </div>
    </section>
  {/if}
</section>

<style>
  .lineage-heading { display: flex; align-items: flex-start; justify-content: space-between; flex-wrap: wrap; gap: 12px; }
  .lineage-heading h2, .lineage-heading h3 { margin: 0; }
  .lineage-heading p, .lineage-help { font-size: var(--text-micro); margin: 4px 0 0; }
  .lineage-rollup { display: flex; flex-wrap: wrap; gap: 8px 12px; font-size: var(--text-micro); }
  .lineage-rollup > span { display: inline-flex; gap: 5px; align-items: center; }
  .lineage-rollup :global(.badge) { font-size: var(--text-micro); }
  .lineage-path { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 20px 0; font-size: var(--text-sm); overflow-wrap: anywhere; }
  /* Every child's share of the whole, in its tone, on one thin line. */
  .lineage-progress { display: flex; gap: 2px; height: 4px; margin-top: 14px; border-radius: 99px; overflow: hidden; }
  .lineage-progress span { background: var(--tone); }
  .lineage-progress .t-neutral { background: var(--line-strong); }
  .lineage-tools { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 12px; margin: 16px 0 12px; }
  .lineage-filters { display: flex; flex-wrap: wrap; gap: 6px; }
  /* A pressed pill carries weight, a tint and an underline, as a chosen segment does, so its state never rests on colour alone. */
  .pill { padding: 4px 10px; color: var(--muted); font-size: var(--text-micro); }
  .pill[aria-pressed='true'] { border-color: color-mix(in srgb, var(--accent) 42%, var(--line)); background: var(--accent-soft); box-shadow: inset 0 -2px 0 var(--accent); color: var(--ink); font-weight: 500; }
  .lineage-inspector { margin-top: 20px; padding-top: 18px; border-top: 1px solid var(--line); font-size: var(--text-sm); }
  .selected-identity { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; margin: 10px 0; }
  .lineage-open { display: inline-flex; align-items: center; gap: 6px; padding: 6px 0; }
</style>

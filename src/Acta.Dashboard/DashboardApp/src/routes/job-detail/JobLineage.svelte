<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { createQueries } from '@tanstack/svelte-query';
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
  import type { JobLineage, JobDetail, JobLineageNode } from './types.ts';
  import { childRollup } from './jobDetailState.ts';
  import { CLUSTER_FROM, LINEAGE_FILTERS, lineageName, lineageProgress, lineageRows, type LineageColumn, type LineageFilter } from './lineageState.ts';
  import { lineageView, type LineageView } from './lineageView.ts';
  import { routes } from '../../routes.ts';
  import { sameRef } from '../../lib/refs.ts';

  // The lines a column draws before the rest are drawn as one: a diagram of them is still one glance.
  const LINE_LIMIT = 8;
  const views = [{ value: 'diagram', label: 'Diagram' }, { value: 'waterfall', label: 'Waterfall' }];
  const filters: [LineageFilter, string][] = [['all', 'All'], ['problems', 'Problems'], ['active', 'Active']];

  let { job, lineage = null }: { job: JobDetail; lineage?: JobLineage | null } = $props();
  const inspectorId = $props.id();
  // The children selected, one a generation: each opens its own children as the next column, and the last is the
  // one inspected. `expanded` says its column draws each child. Refs compare by their bare identity: an address from
  // the API and a bare ref from stored text name one job.
  let path = $state<{ ref: string; expanded: boolean }[]>([]);
  // The filter and the two folds of this job's own children.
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
  const reads = createQueries(() => ({
    queries: path.map((step) => ({
      queryKey: keys.detail('jobs', step.ref),
      queryFn: ({ signal }: { signal: AbortSignal }) => load(step.ref, signal)
    }))
  }));

  let children = $derived(lineage?.children ?? []);
  // A few children are all in view, so they get no filters; and a filter nobody can see filters nothing.
  let filtering = $derived(children.length > 4);
  let shownFilter = $derived(filtering ? filter : 'all');
  let rollup = $derived(childRollup(children));

  // One column a generation, as far as the selections hold: this job's children, then the children of each selected
  // child once its read lists them. A selection its column no longer lists opens nothing and is not inspected.
  let drawn = $derived.by(() => {
    const columns: LineageColumn[] = [];
    const picked: JobLineageNode[] = [];
    for (let source = lineage; source?.children.length; source = reads[columns.length - 1].data?.lineage ?? null) {
      const depth = columns.length;
      const child = source.children.find((candidate) => sameRef(candidate.jobRef, path[depth]?.ref)) ?? null;
      const each = depth ? path[depth - 1].expanded : showAll;
      const rows = lineageRows(source.children, {
        filter: depth ? 'all' : shownFilter,
        collapse: depth ? !each : collapse,
        selectedRef: child?.jobRef ?? null,
        limit: each ? Infinity : LINE_LIMIT
      });
      if (!rows.length) break;
      columns.push({ parent: picked[depth - 1] ?? source.job, count: source.children.length + (source.childrenHasMore ? '+' : ''), rows, selectedRef: child?.jobRef ?? null });
      if (!child) break;
      picked.push(child);
    }
    return { columns, picked };
  });
  let selected = $derived(drawn.picked.at(-1) ?? null);
  let selectedRead = $derived(reads[drawn.picked.length - 1]);
  let selectedDetail = $derived(selectedRead?.data);

  // A changed parent read, from a poll or a refresh, means its descendants may have moved on, so every open column
  // and the inspected child are read again with it. Structural sharing keeps an unchanged lineage the same object,
  // so a quiet poll costs nothing here.
  $effect(() => {
    void lineage;
    untrack(() => path.forEach((_, depth) => void reads[depth]?.refetch()));
  });

  function select(depth: number, ref: string): void {
    path = [...path.slice(0, depth), { ref, expanded: false }];
    void tick().then(() => document.getElementById(inspectorId)?.scrollIntoView({ block: 'nearest', behavior: 'instant' }));
  }
  /** Selects a child of this job, as the status panel does for a failed one: the columns another child opened close. */
  export function inspect(ref: string): void {
    select(0, ref);
  }
  // Asked for each one, the reader gets each one, past the line limit too. The line that was pressed is gone, so
  // the keyboard's place moves to the first of them.
  function expand(depth: number, first: string): void {
    if (depth) path[depth - 1].expanded = true;
    else {
      collapse = false;
      showAll = true;
    }
    void tick().then(() => panel.querySelector<HTMLElement>(`[data-ref="${first}"]`)?.focus());
  }
</script>

<section class="panel focus-lineage" aria-labelledby="job-lineage-heading" id="job-lineage-evidence" bind:this={panel}>
  <div class="lineage-heading">
    <div><h2 id="job-lineage-heading">Lineage</h2><p class="dim">{children.length}{lineage?.childrenHasMore ? '+' : ''} direct child {children.length === 1 ? 'job' : 'jobs'}</p></div>
    <div class="lineage-rollup">{#each rollup as [status, count]}<span><StatusBadge {status} /> {count}</span>{/each}</div>
  </div>

  {#if children.length}
    <!-- The roll-up beside the heading says in words what the bar shows in shares. -->
    <div class="lineage-progress" aria-hidden="true">{#each lineageProgress(children) as segment (segment.tone)}<span class={segment.tone} style:flex-grow={segment.count}></span>{/each}</div>
  {/if}

  {#if lineage}
    {@const view = { job: lineage.job, columns: drawn.columns, onSelect: select, onExpand: expand }}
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
    {#if $lineageView === 'waterfall'}
      {#if lineage.ancestors.length}
        <nav class="lineage-path" aria-label="Ancestor jobs">
          {#if lineage.ancestorsHasMore}<span class="dim">Earlier ancestors…</span>{/if}
          {#each lineage.ancestors as ancestor (ancestor.jobRef)}
            <a href={routes.job(ancestor.jobRef, { namespace: job.jobNamespace })} title={ancestor.jobRef}>{ancestor.jobName}</a><Icon name="chevron-right" />
          {/each}<span>This job</span>
        </nav>
      {/if}
      {#if drawn.columns.length}<LineageWaterfall {...view} />{/if}
    {:else if drawn.columns.length || lineage.ancestors.length}
      <LineageDiagram {...view} ancestors={lineage.ancestors} ancestorsHasMore={lineage.ancestorsHasMore} namespace={job.jobNamespace} />
    {/if}
    {#if children.length}
      {#if !drawn.columns.length}<p class="dim">No children match this filter.</p>{/if}
      {#if showAll && drawn.columns[0]?.rows.length > LINE_LIMIT}<button class="link-button" onclick={() => (showAll = false)}>Show fewer</button>{/if}
      {#if lineage.childrenHasMore}<p class="dim">Showing the first {children.length} children.</p>{/if}
      <p class="lineage-help dim">Select a child to inspect it and open its children.</p>
    {/if}
  {/if}

  {#if selected}
    <section class="lineage-inspector" id={inspectorId} aria-label="Selected child">
      <!-- Closing steps back a generation: the column this child opened goes, and the child selected before it is inspected. -->
      <div class="lineage-heading"><h3>{lineageName(selected)}</h3><button class="icon-btn" title="Close child inspector" aria-label="Close child inspector" onclick={() => (path = path.slice(0, drawn.picked.length - 1))}><Icon name="x" /></button></div>
      <div class="selected-identity"><StatusBadge status={selectedDetail?.job.status ?? selected.status} /><JobRef value={selected.jobRef} copy /><span class="dim">Updated <RelativeTime value={selected.modifiedAtUtc} /></span></div>
      {#if selectedRead.isPending}<StateView loading={true} loadingText="Loading child details…" />
      {:else if selectedRead.error}<StateView error={selectedRead.error.message} onRetry={() => selectedRead.refetch()} />
      {:else if selectedDetail}
        {@const sentence = selectedDetail.explain?.reason ?? selectedDetail.explain?.headline ?? 'Open this job for its complete execution details.'}
        <!-- A sentence that only repeats the badge beside it, such as "Succeeded.", is left out. -->
        {#if sentence.toLowerCase() !== `${selectedDetail.job.status}.`.toLowerCase()}<p>{sentence}</p>{/if}
        {#if selectedDetail.lineage?.childrenHasMore}<p class="dim">Showing the first {selectedDetail.lineage.children.length} children of {lineageName(selected)}.</p>{/if}
      {:else}<p class="dim">This job is no longer available. Its recorded lineage is shown above.</p>{/if}
      <div class="control-row"><a class="lineage-open" href={routes.job(selected.jobRef, { namespace: job.jobNamespace })}>Open job detail<Icon name="chevron-right" /></a></div>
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
  .lineage-path { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin: 0 0 12px; font-size: var(--text-sm); overflow-wrap: anywhere; }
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

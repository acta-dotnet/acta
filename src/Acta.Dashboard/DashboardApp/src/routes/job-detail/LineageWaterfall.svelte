<script lang="ts">
  import StatusBadge from '../../components/StatusBadge.svelte';
  import { compactRef, sameRef } from '../../lib/refs.ts';
  import { now } from '../../time.ts';
  import { columnLabel, elapsedText, inspectedRef, isActiveChild, lineageAxis, lineageName, lineageSpan, lineageTone, rowJobs, rowKey, rowTone, type LineageColumn } from './lineageState.ts';
  import type { JobLineageNode } from './types.ts';

  let {
    job,
    columns,
    onSelect,
    onExpand
  }: {
    job: JobLineageNode;
    columns: LineageColumn[];
    onSelect: (depth: number, ref: string) => void;
    onExpand: (depth: number, first: string) => void;
  } = $props();

  // The shared clock moves with every read the page makes, so a bar that still runs grows as the page polls.
  let axis = $derived(lineageAxis([job, ...columns.flatMap((column) => column.rows.flatMap(rowJobs))], $now));
  let inspected = $derived(inspectedRef(columns));
</script>

<!-- One line of the waterfall: the status and the name, the bar from the first start to the last end, and its length. -->
{#snippet cells(tone: string, status: string | null, jobs: JobLineageNode[], name: string, jobName: string | null, ref: string | null)}
  {@const span = lineageSpan(jobs, axis)}
  <span class="job">{#if status}<StatusBadge {status} />{:else}<span class="no-status"></span>{/if}<span class="names"><span class="child-name">{name}</span>{#if jobName}<span class="child-job">{jobName}</span>{/if}{#if ref}<span class="child-ref mono">{compactRef(ref)}</span>{/if}</span></span>
  <span class="lane"><span class="bar {tone}" class:live={jobs.some(isActiveChild)} style:left="{span.left}%" style:width="{span.width}%"></span></span>
  <span class="elapsed">{elapsedText(span.elapsedMs)}</span>
{/snippet}

<!-- A column's lines, a level in, and under its selected child the lines of the column that child opened. -->
{#snippet generation(depth: number)}
  {@const column = columns[depth]}
  <div role="group" aria-label={columnLabel(column, depth)} style:--depth={depth + 1}>
    {#each column.rows as row (rowKey(row))}
      {#if row.kind === 'child'}
        {@const child = row.child}
        {@const selected = sameRef(column.selectedRef, child.jobRef)}
        <button class="lineage-line child" class:failed={child.status === 'failed'} class:selected class:inspected={sameRef(inspected, child.jobRef)} aria-pressed={selected} title={child.jobRef} data-ref={child.jobRef} onclick={() => onSelect(depth, child.jobRef)}>
          {@render cells(lineageTone(child.status), child.status, [child], lineageName(child), child.childName ? child.jobName : null, child.jobRef)}
        </button>
        {#if selected && columns[depth + 1]}{@render generation(depth + 1)}{/if}
      {:else}
        <button class="lineage-line child" onclick={() => onExpand(depth, row.children[0].jobRef)}>
          {@render cells(rowTone(row), row.kind === 'cluster' ? 'succeeded' : null, row.children, row.children.length + (row.kind === 'cluster' ? ' children' : ' more'), 'Show each one', null)}
        </button>
      {/if}
    {/each}
  </div>
{/snippet}

<div class="waterfall">
  <div class="lineage-line head"><span>Job</span><span class="axis"><span>0 s</span><span>{elapsedText(axis.end - axis.start)}</span></span><span class="elapsed">Elapsed</span></div>
  <div class="lineage-line">{@render cells(lineageTone(job.status), job.status, [job], 'This job', job.jobName, job.jobRef)}</div>
  {@render generation(0)}
</div>

<style>
  .waterfall { border-top: 1px solid var(--line); border-bottom: 1px solid var(--line); font-size: var(--text-sm); }
  /* A line is ruled off by a shadow, not a border: a button's border takes the colour every button's does on hover. */
  .lineage-line { display: grid; grid-template-columns: minmax(0, 1.15fr) minmax(0, 1fr) 5.5em; align-items: center; gap: 0 14px; width: 100%; min-height: 36px; padding: 5px 8px; border: 0; border-radius: 0; background: none; box-shadow: inset 0 1px 0 var(--line-subtle); color: var(--ink); font-size: inherit; text-align: left; }
  .lineage-line.head { box-shadow: none; }
  .head { min-height: 0; padding-block: 7px; color: var(--muted); font-size: var(--text-micro); font-weight: 500; }
  .axis { display: flex; justify-content: space-between; font-variant-numeric: lining-nums tabular-nums; }
  button.lineage-line:hover { background: var(--panel-subtle); color: var(--ink); }
  button.lineage-line.failed { background: color-mix(in srgb, var(--bad) 5.5%, transparent); }
  /* Every selected child along the path takes the accent's bar; the one the inspector shows takes its tint too. */
  button.lineage-line.selected { box-shadow: inset 2px 0 0 var(--accent), inset 0 1px 0 var(--line-subtle); }
  button.lineage-line.inspected { background: color-mix(in srgb, var(--accent) 8%, transparent); }
  /* A ring outside a line would lie over the lines beside it. */
  button.lineage-line:focus-visible { outline-offset: -2px; }

  .job { display: flex; align-items: baseline; gap: 10px; min-width: 0; overflow: hidden; white-space: nowrap; }
  /* The status words differ in length: one width for them, and for the place of a line that has none, keeps the names in a column. */
  .job :global(.badge), .no-status { flex: none; width: 7.6em; color: var(--muted); font-size: var(--text-micro); }
  .child .job { padding-left: calc(var(--depth) * 14px); }
  .names { display: flex; align-items: baseline; gap: 10px; min-width: 0; }
  .child-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; font-weight: 500; }
  .child-job, .child-ref { color: var(--muted); font-size: var(--text-micro); }
  /* Where the line is short the job name gives way first, whole, before the name its parent gave loses a letter. */
  .child-job { flex-shrink: 1000; min-width: 0; overflow: hidden; text-overflow: ellipsis; }

  .lane { position: relative; height: 22px; margin-right: 4px; }
  /* A bar takes its place at once: a poll that moves it is a new fact, not a motion. */
  .bar { position: absolute; top: 50%; height: 6px; min-width: 3px; margin-top: -3px; border-radius: 99px; background: var(--tone); }
  .bar.t-neutral { background: var(--line-strong); }
  /* A bar that still runs ends in a round head, so it does not read as finished by its colour alone. */
  .bar.live::after { content: ''; position: absolute; top: 50%; right: -3px; width: 8px; height: 8px; margin-top: -4px; border-radius: 50%; background: var(--tone); box-shadow: 0 0 0 3px var(--tone-bg); }
  .elapsed { color: var(--muted); font-family: var(--font-mono); font-size: var(--text-micro); text-align: right; white-space: nowrap; }
  .head .elapsed { font-family: inherit; }

  /* On a narrow page a job takes the whole line, and its bar the line under it, beside its length. The name a parent
     gave tells its children apart; a job without one keeps its reference, under its job name where the face leaves
     the two no room on one line, so neither is cut for the other. */
  @container (max-width: 700px) {
    .lineage-line { grid-template-columns: minmax(0, 1fr) 5.5em; }
    .job { grid-column: 1 / -1; }
    .names { flex-wrap: wrap; row-gap: 2px; }
    .axis, .child-job, .child-job + .child-ref { display: none; }
  }
</style>

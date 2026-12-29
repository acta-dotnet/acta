<script lang="ts">
  import StatusBadge from '../../components/StatusBadge.svelte';
  import { compactRef, sameRef } from '../../lib/refs.ts';
  import { routes } from '../../routes.ts';
  import { now } from '../../time.ts';
  import { columnLabel, inspectedRef, leadTone, lineageAncestors, lineageElapsed, lineageName, lineageTone, rowKey, rowTone, type LineageColumn } from './lineageState.ts';
  import type { JobLineageNode } from './types.ts';

  let {
    job,
    ancestors,
    ancestorsHasMore,
    namespace,
    columns,
    onSelect,
    onExpand
  }: {
    job: JobLineageNode;
    ancestors: JobLineageNode[];
    ancestorsHasMore: boolean;
    namespace: string;
    columns: LineageColumn[];
    onSelect: (depth: number, ref: string) => void;
    onExpand: (depth: number, first: string) => void;
  } = $props();

  let stage: HTMLElement;
  let line = $derived(lineageAncestors(ancestors, ancestorsHasMore));
  let inspected = $derived(inspectedRef(columns));

  // A column that comes or goes leaves the newest generation in view, at once: a stage its columns outgrow shows its end.
  $effect(() => {
    void columns.length;
    stage.scrollLeft = stage.scrollWidth;
  });

  // A wire is drawn in units of one line of the stack it enters, and the drawing is stretched over that stack with
  // half a gap above and below it. Capsules are equally tall and every stack stands centred on one axis, so a wire
  // that leaves the middle of the capsule `from` lines down the stack before starts this many lines down its own.
  function leaves(lines: number, before: number, from: number): number {
    return lines / 2 + from + 0.5 - before / 2;
  }
</script>

{#snippet wires(tones: string[], start: number)}
  <svg class="wires" viewBox="0 0 100 {tones.length}" preserveAspectRatio="none" aria-hidden="true">
    {#each tones as tone, index (index)}<path class={tone} d="M 0 {start} C 50 {start}, 50 {index + 0.5}, 100 {index + 0.5}" />{/each}
  </svg>
{/snippet}

<!-- A capsule's two lines. Siblings often share a job name (a fan-out starts many of one kind), so each also carries its compact reference; JobRef is interactive and cannot sit inside a capsule that is a control. -->
{#snippet face(node: JobLineageNode, name: string)}
  <span class="node-line"><span class="child-name">{name}</span><StatusBadge status={node.status} /></span>
  <span class="node-sub">{#if name !== node.jobName}<span class="child-job">{node.jobName}</span>{/if}<span class="child-ref mono">{compactRef(node.jobRef)}</span><span class="node-time">{lineageElapsed(node, $now)}</span></span>
{/snippet}

<!-- Where wires leave a capsule, or would: a child that has children carries the port before it is selected. -->
{#snippet port(tone: string)}<span class="port {tone}" aria-hidden="true"></span>{/snippet}

<div class="stage" bind:this={stage}>
  <div class="diagram">
    {#if line.earlier}
      <div class="column"><span class="column-head"></span><p class="earlier">{line.earlier} earlier {line.earlier === '1' ? 'ancestor' : 'ancestors'}</p></div>
    {/if}
    {#each line.drawn as ancestor, index (ancestor.job.jobRef)}
      <div class="column single">
        <span class="column-head">{ancestor.heading}</span>
        <div class="stack">
          {#if index > 0 || line.earlier}{@render wires([lineageTone(ancestor.job.status)], 0.5)}{/if}
          <a class="lineage-node {lineageTone(ancestor.job.status)}" href={routes.job(ancestor.job.jobRef, { namespace })} title={ancestor.job.jobRef}>
            {@render face(ancestor.job, ancestor.job.jobName)}{@render port(lineageTone((line.drawn[index + 1]?.job ?? job).status))}
          </a>
        </div>
      </div>
    {/each}
    <!-- The page is this job's detail, so its capsule is not a control. -->
    <div class="column single">
      <span class="column-head">This job</span>
      <div class="stack">
        {#if line.drawn.length}{@render wires([lineageTone(job.status)], 0.5)}{/if}
        <div class="lineage-node parent {lineageTone(job.status)}">{@render face(job, job.jobName)}{#if columns.length}{@render port(leadTone(columns[0].rows))}{/if}</div>
      </div>
    </div>
    {#each columns as column, depth (column.parent.jobRef)}
      {@const before = columns[depth - 1]}
      {@const from = before ? before.rows.findIndex((row) => row.kind === 'child' && sameRef(row.child.jobRef, before.selectedRef)) : 0}
      {@const next = columns[depth + 1]}
      <div class="column generation" style:--depth={depth}>
        <span class="column-head"><span class="what">{columnLabel(column, depth)}</span> <span class="count">{column.count}</span></span>
        <div class="stack children" role="group" aria-label={columnLabel(column, depth)}>
          {@render wires(column.rows.map(rowTone), leaves(column.rows.length, before?.rows.length ?? 1, from))}
          {#each column.rows as row (rowKey(row))}
            {#if row.kind === 'child'}
              {@const child = row.child}
              {@const selected = sameRef(column.selectedRef, child.jobRef)}
              <button class="lineage-node {lineageTone(child.status)}" class:failed={child.status === 'failed'} class:selected class:inspected={sameRef(inspected, child.jobRef)} aria-pressed={selected} title={child.jobRef} data-ref={child.jobRef} onclick={() => onSelect(depth, child.jobRef)}>
                {@render face(child, lineageName(child))}
                {#if selected && next}{@render port(leadTone(next.rows))}{:else if child.hasChildren}{@render port('t-neutral')}<span class="sr-only">has children</span>{/if}
              </button>
            {:else}
              <button class="lineage-node cluster {rowTone(row)}" onclick={() => onExpand(depth, row.children[0].jobRef)}>
                <span class="node-line"><span class="child-name">{row.children.length} {row.kind === 'cluster' ? 'children' : 'more'}</span>{#if row.kind === 'cluster'}<StatusBadge status="succeeded" />{/if}</span>
                <span class="node-sub">Show each one</span>
              </button>
            {/if}
          {/each}
        </div>
      </div>
    {/each}
  </div>
</div>

<style>
  /* A recessed stage with a faint dot grid: the capsules stand on it as figures, a white capsule on Light included. */
  .stage { padding: 14px 16px 22px; border: 1px solid var(--line); border-radius: var(--radius-panel); background: radial-gradient(circle, var(--line-strong) 0.5px, transparent 1px) 0 0 / 18px 18px var(--recessed); overflow-x: auto; }
  /* Sized by its text, never by the page: the diagram keeps its width however wide the stage is. Every column is a
     heading over a stack, and the headings are equally tall, so columns centred on each other stand their stacks on
     one axis. */
  .diagram { --gap: 12px; display: flex; align-items: center; width: max-content; margin: 0 auto; font-size: var(--text-sm); }
  .column { --wire: 5em; display: grid; row-gap: 6px; }
  .column.single { --wire: 3em; }
  .column + .column { margin-left: var(--wire); }
  /* A heading takes its column's width and never widens it: a long name gives way with an ellipsis. */
  .column-head { display: flex; gap: 0.45em; width: 0; min-width: 100%; height: 1.5em; color: var(--muted); font-size: var(--text-micro); line-height: 1.5em; white-space: nowrap; }
  .what { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .count { font-variant-numeric: lining-nums tabular-nums; }
  .stack { position: relative; display: grid; grid-auto-rows: 1fr; gap: var(--gap); width: 19em; min-width: 0; }
  .single .stack { width: 17em; }
  /* The ancestors this diagram does not draw, where a capsule would stand: the chain goes on to the left. */
  .earlier { display: grid; align-content: center; margin: 0; padding-right: 0.6em; color: var(--muted); font-size: var(--text-micro); white-space: nowrap; }

  .wires { position: absolute; right: 100%; top: calc(var(--gap) / -2); width: var(--wire); height: calc(100% + var(--gap)); overflow: visible; }
  .wires path { fill: none; stroke: var(--tone); stroke-width: 1.35px; vector-effect: non-scaling-stroke; }
  /* A wire with nothing to report, to a job that succeeded or has not begun, is drawn at half strength. */
  .wires path:is(.t-ok, .t-neutral) { opacity: 0.5; }
  .wires path.t-bad { stroke-width: 1.75px; }
  /* An executing job's wire is dashed and stands still: a state that lasts is drawn, not animated. */
  .wires path.t-run { stroke-dasharray: 5 4; }

  .lineage-node { position: relative; display: grid; align-content: center; gap: 3px; min-width: 0; padding: 9px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--panel); color: var(--ink); font-size: inherit; text-align: left; text-decoration: none; box-shadow: 0 1px 2px var(--shadow), inset 0 1px 0 rgba(255, 255, 255, 0.05); }
  :is(a, button).lineage-node:hover { border-color: var(--line-strong); color: var(--ink); box-shadow: 0 3px 8px var(--shadow), inset 0 1px 0 rgba(255, 255, 255, 0.05); }
  .lineage-node.failed { border-color: color-mix(in srgb, var(--bad) 58%, var(--line)); background: color-mix(in srgb, var(--bad) 6%, var(--panel)); }
  /* Every selected child along the path takes the accent's edge; the one the inspector shows takes a second line of it. */
  .lineage-node.selected { border-color: var(--accent); }
  .lineage-node.inspected { outline: 1px solid var(--accent); outline-offset: 0; }
  .lineage-node:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  /* A port where a wire enters a capsule and where wires leave one, in the wire's tone. */
  .wires ~ .lineage-node::before, .port { content: ''; position: absolute; top: 50%; width: 3px; height: 3px; margin-top: -1.5px; border-radius: 50%; background: var(--tone); }
  .wires ~ .lineage-node::before { left: -2.5px; }
  .port { right: -2.5px; }
  /* Several children drawn as one: the edge of a second card shows behind the first. */
  .cluster::after { content: ''; position: absolute; inset: 5px -5px -5px 5px; border: solid var(--line); border-width: 0 1px 1px 0; border-radius: 0 0 8px; pointer-events: none; }

  .node-line { display: flex; align-items: baseline; justify-content: space-between; gap: 10px; min-width: 0; }
  .node-line :global(.badge) { flex: none; color: var(--muted); font-size: var(--text-micro); }
  .child-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-weight: 500; }
  /* One line height whatever the line holds, a lone reference in its smaller face included: every capsule is equally tall. */
  .node-sub { display: flex; align-items: baseline; gap: 8px; height: 1.5em; min-width: 0; color: var(--muted); font-size: var(--text-micro); line-height: 1.5em; white-space: nowrap; }
  .child-job { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .child-ref { flex: none; }
  /* How long the job has run, at the line's end, in the face the waterfall writes it in. */
  .node-time { flex: none; margin-left: auto; font-family: var(--font-mono); }

  /* On a narrow page the columns stand under each other: the ancestors over this job, then each generation under the
     one before it, a level in and joined by one rule. */
  @container (max-width: 700px) {
    .stage { padding: 12px; }
    .diagram { flex-direction: column; align-items: stretch; row-gap: var(--gap); width: auto; }
    .column + .column { margin-left: 0; }
    .stack, .single .stack { width: auto; }
    .column + .generation { margin-left: calc(8px + var(--depth) * 14px); padding-left: 14px; border-left: 1px solid var(--line-strong); }
    .wires, .port, .wires ~ .lineage-node::before { display: none; }
  }
</style>

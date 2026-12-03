<script lang="ts">
  import StatusBadge from '../../components/StatusBadge.svelte';
  import { compactRef, sameRef } from '../../lib/refs.ts';
  import { leadTone, lineageTone, type LineageRow } from './lineageState.ts';
  import type { JobLineageNode } from './types.ts';

  let {
    parent,
    parentLabel,
    rows,
    selectedRef,
    onSelect,
    onExpand
  }: {
    parent: JobLineageNode;
    parentLabel: string;
    rows: LineageRow[];
    selectedRef: string | null;
    onSelect: (ref: string) => void;
    onExpand: (first: string) => void;
  } = $props();

  // A wire is drawn in units of one line of the stack, and the drawing is stretched over the stack with half a gap
  // above and below it. The lines are equally tall, so a wire meets the middle of its node at any text size, and the
  // parent, centred beside the stack, stands at the middle of the drawing.
  let middle = $derived(rows.length / 2);
</script>

<div class="stage">
  <div class="diagram">
    <!-- The page is this job's detail, and the path above leads back from a branch, so the parent is not a control. -->
    <div class="lineage-node parent {leadTone(rows)}">
      <span class="node-line"><span class="child-name">{parentLabel}</span><StatusBadge status={parent.status} /></span>
      <span class="node-sub">{#if parentLabel !== parent.jobName}<span class="child-job">{parent.jobName}</span>{/if}<span class="child-ref mono">{compactRef(parent.jobRef)}</span></span>
    </div>
    <div class="children" role="group" aria-label="Child jobs">
      <svg class="wires" viewBox="0 0 100 {rows.length}" preserveAspectRatio="none" aria-hidden="true">
        {#each rows as row, index (row.kind === 'child' ? row.child.jobRef : '')}
          <path class={row.kind === 'child' ? lineageTone(row.child.status) : 't-ok'} d="M 0 {middle} C 50 {middle}, 50 {index + 0.5}, 100 {index + 0.5}" />
        {/each}
      </svg>
      <!-- Siblings often share a job name (a fan-out starts many of one kind), so each node also carries its compact reference; JobRef is interactive and cannot sit inside the node's button. -->
      {#each rows as row (row.kind === 'child' ? row.child.jobRef : '')}
        {#if row.kind === 'child'}
          {@const child = row.child}
          <button class="lineage-node {lineageTone(child.status)}" class:failed={child.status === 'failed'} class:selected={sameRef(selectedRef, child.jobRef)} aria-pressed={sameRef(selectedRef, child.jobRef)} title={child.jobRef} data-ref={child.jobRef} onclick={() => onSelect(child.jobRef)}>
            <span class="node-line"><span class="child-name">{child.childName ?? child.jobName}</span><StatusBadge status={child.status} /></span>
            <span class="node-sub">{#if child.childName}<span class="child-job">{child.jobName}</span>{/if}<span class="child-ref mono">{compactRef(child.jobRef)}</span></span>
          </button>
        {:else}
          <button class="lineage-node cluster t-ok" onclick={() => onExpand(row.children[0].jobRef)}>
            <span class="node-line"><span class="child-name">{row.children.length} children</span><StatusBadge status="succeeded" /></span>
            <span class="node-sub">Show each one</span>
          </button>
        {/if}
      {/each}
    </div>
  </div>
</div>

<style>
  /* A recessed stage with a faint dot grid: the nodes stand on it as figures, a white node on Light included. */
  .stage { padding: 22px 16px; border: 1px solid var(--line); border-radius: var(--radius-panel); background: radial-gradient(circle, var(--line-strong) 0.5px, transparent 1px) 0 0 / 18px 18px var(--recessed); overflow-x: auto; }
  /* Sized by its text, never by the page: the diagram keeps its width however wide the stage is. */
  .diagram { --gap: 12px; display: grid; grid-template-columns: 17em 19em; column-gap: 5em; align-items: center; width: max-content; margin: 0 auto; font-size: var(--text-sm); }
  .children { position: relative; display: grid; grid-auto-rows: 1fr; gap: var(--gap); min-width: 0; }
  .wires { position: absolute; right: 100%; top: calc(var(--gap) / -2); width: 5em; height: calc(100% + var(--gap)); overflow: visible; }
  .wires path { fill: none; stroke: var(--tone); stroke-width: 1.35px; vector-effect: non-scaling-stroke; }
  /* A wire with nothing to report, to a child that succeeded or has not begun, is drawn at half strength. */
  .wires path:is(.t-ok, .t-neutral) { opacity: 0.5; }
  .wires path.t-bad { stroke-width: 1.75px; }
  /* An executing child's wire is dashed and stands still: a state that lasts is drawn, not animated. */
  .wires path.t-run { stroke-dasharray: 5 4; }

  .lineage-node { position: relative; display: grid; align-content: center; gap: 3px; min-width: 0; padding: 9px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--panel); color: var(--ink); font-size: inherit; text-align: left; box-shadow: 0 1px 2px var(--shadow), inset 0 1px 0 rgba(255, 255, 255, 0.05); }
  button.lineage-node:hover { border-color: var(--line-strong); color: var(--ink); box-shadow: 0 3px 8px var(--shadow), inset 0 1px 0 rgba(255, 255, 255, 0.05); }
  .lineage-node.failed { border-color: color-mix(in srgb, var(--bad) 58%, var(--line)); background: color-mix(in srgb, var(--bad) 6%, var(--panel)); }
  .lineage-node.selected { border-color: var(--accent); outline: 1px solid var(--accent); outline-offset: 0; }
  .lineage-node:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
  /* Paper is flat: a card on it is its hairline and nothing under it. */
  :global(:root[data-theme='paper']) .lineage-node { box-shadow: none; }
  /* A port where a wire leaves the parent and where it enters a child, in the wire's tone. */
  .parent::after, .children .lineage-node::before { content: ''; position: absolute; top: 50%; width: 3px; height: 3px; margin-top: -1.5px; border-radius: 50%; background: var(--tone); }
  .parent::after { right: -2.5px; }
  .children .lineage-node::before { left: -2.5px; }
  /* Several children drawn as one: the edge of a second card shows behind the first. */
  .cluster::after { content: ''; position: absolute; inset: 5px -5px -5px 5px; border: solid var(--line); border-width: 0 1px 1px 0; border-radius: 0 0 8px; pointer-events: none; }

  .node-line { display: flex; align-items: center; justify-content: space-between; gap: 10px; min-width: 0; }
  .node-line :global(.badge) { flex: none; color: var(--muted); font-size: var(--text-micro); }
  .child-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-weight: 500; }
  /* One line height whatever the line holds, a lone reference in its smaller face included: every capsule is equally tall. */
  .node-sub { display: flex; gap: 8px; min-width: 0; color: var(--muted); font-size: var(--text-micro); line-height: 1.5em; white-space: nowrap; }
  .child-job { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .child-ref { flex: none; }

  /* On a narrow page the children stand under their parent, joined by one rule. */
  @container (max-width: 700px) {
    .stage { padding: 12px; }
    .diagram { grid-template-columns: minmax(0, 1fr); row-gap: var(--gap); width: auto; }
    .children { margin-left: 8px; padding-left: 14px; border-left: 1px solid var(--line-strong); }
    .wires, .parent::after, .children .lineage-node::before { display: none; }
  }
</style>

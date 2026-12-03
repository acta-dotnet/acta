<script lang="ts">
  import { now, secondNow } from '../time';
  import { displayFormatter } from '../format';
  import { appearance } from '../theme/appearance';
  import { hoverPopover } from '../lib/hoverPopover';
  // `distance` holds a time to its distance from now whatever the Timestamps setting, for a spot beside an instant
  // that is already written out.
  let { value, title = null, distance = false }: { value: string | null; title?: string | null; distance?: boolean } = $props();
  const detailId = $props.id();
  const anchor = `--time-${detailId}`;

  // Sub-minute values are the ones worth animating: the next run of a 5-second cron, a job that
  // just failed. Those follow the second clock; anything further out only changes on the minute
  // and stays on the shared minute clock. Both stores are subscribed, but the rendered text only
  // changes when the chosen tick changes, so a far-off timestamp costs nothing per second. Only
  // visible rows are mounted (ActaGrid virtualizes past 100 rows), so this stays cheap on a grid.
  let target = $derived(value ? Date.parse(value) : Number.NaN);
  let tick = $derived(
    Number.isFinite(target) && Math.abs(target - $now) < 90_000 ? $secondNow : $now
  );
  let reading = $derived(distance ? 'relative' : $appearance.timestamps);
  let shown = $derived(displayFormatter.time(value, tick, reading));
</script>

<!-- The popover sits inside the time's own span: a sibling on its own line would leave a space before
     whatever punctuation follows the time. The card states the instant in the browser's zone, then the value as the
     API returned it, marked UTC. Where the time is written out, it adds the distance from now. -->
{#if value}
  <span class="relative-time"><button class="value-detail" type="button" popovertarget={detailId} style:anchor-name={anchor} use:hoverPopover aria-label={`${shown}. Show exact date and time.`}>{shown}</button><span id={detailId} popover="auto" class="technical-popover" style:position-anchor={anchor} role="note"><strong>Date and time</strong><br />{title ?? displayFormatter.timestamp(value)}<br /><span class="dim">UTC <span class="mono">{value}</span></span>{#if reading !== 'relative'}<br /><span class="dim">{displayFormatter.relativeTime(value, tick)}</span>{/if}</span></span>
{:else}
  <span class="dim">·</span>
{/if}

<style>
  /* An instant written out has a space in it, and a line never breaks there. */
  .relative-time > button { white-space: nowrap; }
</style>

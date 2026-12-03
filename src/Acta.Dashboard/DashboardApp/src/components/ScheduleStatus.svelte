<script lang="ts">
  import { now } from '../time';
  import { displayFormatter } from '../format';
  import { appearance } from '../theme/appearance';

  let { status, pausedUntilUtc = null }: { status: string; pausedUntilUtc?: string | null } = $props();
  let countdownNow = $state(Date.now());
  let target = $derived(pausedUntilUtc ? new Date(pausedUntilUtc).getTime() : 0);
  let displayedNow = $derived(
    target && Math.abs(target - countdownNow) <= 60_000 ? countdownNow : Math.max($now, countdownNow)
  );

  $effect(() => {
    const current = Math.max($now, Date.now());
    if (!target || Math.abs(target - current) > 60_000) return;
    countdownNow = current;
    const id = setInterval(() => {
      countdownNow = Date.now();
      if (countdownNow > target + 60_000) clearInterval(id);
    }, 1000);
    return () => clearInterval(id);
  });
</script>

{#if status === 'paused'}
  <span class="badge held">paused</span>
  {#if pausedUntilUtc}
    <span class="release" title={displayFormatter.timestamp(pausedUntilUtc)}>resumes {displayFormatter.time(pausedUntilUtc, displayedNow, $appearance.timestamps)}</span>
  {:else}
    <span class="release dim">until resumed</span>
  {/if}
{:else if status === 'orphaned'}
  <span class="badge" title="The declaration was removed from the catalog.">orphaned</span>
{:else}
  <span class="badge ok">{status}</span>
{/if}

<style>
  /* On the badge's own line: a second line would grow a list row. */
  .release {
    font-size: var(--text-sm);
    color: var(--muted);
  }
</style>

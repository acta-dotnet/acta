<script lang="ts">
  // A compact "is what I'm looking at current?" instrument for a query: one frame of cells, reload then pause, and
  // before them a status cell only for a state worth reading. A polled view in good order shows no status at all: a
  // mark that is always there, moving or still, is noise beside the two buttons that already say the view is live.
  // The live region below reports meaningful state transitions.
  import { now } from '../time';
  import { online, sessionExpired } from '../api';
  import { livePaused } from '../polling';
  import { displayFormatter } from '../format';
  import Icon from './Icon.svelte';

  let {
    dataUpdatedAt = 0,
    isFetching = false,
    isError = false,
    polling = true,
    onRefresh = () => {}
  }: {
    dataUpdatedAt?: number;
    isFetching?: boolean;
    isError?: boolean;
    polling?: boolean;
    onRefresh?: () => void;
  } = $props();

  let stampIso = $derived(dataUpdatedAt ? new Date(dataUpdatedAt).toISOString() : '');
  let paused = $derived(polling && $livePaused);
  let failed = $derived(!$online || isError || $sessionExpired);
  let exact = $derived(stampIso ? 'Updated ' + displayFormatter.timestamp(stampIso) : '');
  let announcement = $state('');
  let initialized = false;
  let previousOnline = true;
  let previousFetching = false;
  let previousError = false;
  let previousPaused = false;

  // An age is stated to the minute, so the words rarely change.
  let age = $derived($now - dataUpdatedAt < 60_000 ? 'just now' : displayFormatter.relativeTime(stampIso, $now));
  let label = $derived.by(() => {
    if ($sessionExpired) return 'Session ended';
    // The host strip states the outage; here it is only how old the data on screen is.
    if (!$online) return stampIso ? 'Offline · ' + age : 'Offline';
    if (paused) return 'Paused';
    if (isError) return 'Update failed';
    if (polling) return '';
    if (isFetching) return 'Updating…';
    if (!stampIso) return '';
    return 'Updated ' + age;
  });

  $effect(() => {
    const currentOnline = $online;
    const currentPaused = paused;

    if (initialized) {
      if (previousOnline !== currentOnline) {
        announcement = currentOnline ? 'Reconnected.' : 'Backend connection lost.';
      } else if (previousPaused !== currentPaused) {
        announcement = currentPaused ? 'Live updates paused.' : 'Live updates resumed.';
      } else if (!previousError && isError) {
        announcement = 'Refresh failed.';
      } else if (previousFetching && !isFetching && !isError) {
        announcement = 'Refresh succeeded.';
      }
    }

    initialized = true;
    previousOnline = currentOnline;
    previousFetching = isFetching;
    previousError = isError;
    previousPaused = currentPaused;
  });
</script>

<div class="freshness">
  {#if label}
    <span class="freshness-status" class:bad={failed} title={exact || undefined}>
      {#if polling || failed}<span class="freshness-mark" aria-hidden="true"></span>{/if}
      <span class="freshness-label">{label}</span>
    </span>
  {/if}
  <button class="iconly" class:spinning={isFetching} title="Refresh now" aria-label="Refresh now" disabled={$sessionExpired} onclick={() => onRefresh()}>
    <Icon name="reload" />
  </button>
  {#if polling}
    <button
      class="iconly"
      disabled={$sessionExpired}
      title={$livePaused ? 'Resume live updates' : 'Pause live updates'}
      aria-label={$livePaused ? 'Resume live updates' : 'Pause live updates'}
      aria-pressed={$livePaused}
      onclick={() => livePaused.update((p) => !p)}>
      <Icon name={$livePaused ? 'play' : 'pause'} />
    </button>
  {/if}
  {#if !label && exact}<span class="sr-only">{exact}</span>{/if}
  <span class="sr-only" aria-live="polite">{announcement}</span>
</div>

<style>
  /* The status, reload, and pause are one instrument: one frame of cells parted by hairlines. Beside a page's action
     the frame takes that action's height. */
  .freshness {
    display: inline-flex;
    align-self: stretch;
    box-sizing: border-box;
    min-height: 32px;
    border: 1px solid var(--line);
    border-radius: var(--radius-control);
    background: var(--panel);
    color: var(--muted);
    font-size: var(--text-xs);
    overflow: hidden;
  }
  .freshness-status,
  .freshness .iconly {
    display: inline-flex;
    flex: none;
    align-items: center;
    justify-content: center;
    box-sizing: border-box;
  }
  .freshness-status { gap: 6px; padding: 0 10px; }
  .freshness .iconly {
    width: 31px;
    padding: 0;
    border: 0;
    border-radius: 0;
    background: none;
    color: inherit;
  }
  .freshness .iconly:not(:first-child) { border-left: 1px solid var(--line-subtle); }
  .freshness .iconly:hover:not(:disabled) { border-color: var(--line-subtle); background: var(--panel-hover); color: var(--ink); }
  /* A ring outside a cell would lie under the frame's edge. */
  .freshness .iconly:focus-visible { outline-offset: -2px; }

  /* A state of a polled view is a dot beside its words: hollow while paused, solid in the failure colour. */
  .freshness-mark { box-sizing: border-box; width: 7px; height: 7px; border: 1.5px solid var(--muted); border-radius: 50%; }
  .bad .freshness-mark { border-color: var(--bad); background: var(--bad); }
  .freshness-label { white-space: nowrap; }

  /* Reload turns while a read is in flight. A read that answers at once never starts it, so a poll does not tick. */
  .freshness .spinning :global(.ic) { color: var(--ink); transition: color 0s 150ms; animation: freshness-spin 0.9s linear 150ms infinite; }
  @keyframes freshness-spin {
    to { transform: rotate(360deg); }
  }
  @media (prefers-reduced-motion: reduce) {
    .freshness .spinning :global(.ic) { animation: none; }
  }
</style>

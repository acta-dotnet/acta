<script lang="ts">
  import { sessionExpired } from '../api';

  let {
    loading = false,
    error = null,
    loadingText = 'Loading...',
    emptyText = 'Nothing here.',
    onRetry = null
  }: {
    loading?: boolean;
    error?: string | null;
    loadingText?: string;
    emptyText?: string;
    onRetry?: (() => void) | null;
  } = $props();

  // Show the loading line only if the load outlasts this delay, so a fast load (e.g. a local backend
  // on F5) never flashes "Loading..." before the grid appears.
  let showLoading = $state(false);
  let timer: ReturnType<typeof setTimeout> | undefined;

  $effect(() => {
    clearTimeout(timer);
    if (loading) {
      timer = setTimeout(() => (showLoading = true), 200);
    } else {
      showLoading = false;
    }

    return () => clearTimeout(timer);
  });
</script>

{#if loading}
  {#if showLoading}<div class="state">{loadingText}</div>{/if}
{:else if error && $sessionExpired}
  <!-- The session banner says what happened; a grid repeating it would only add noise. -->
{:else if error}
  <div class="state error" role="alert">
    <span>{error}</span>
    {#if onRetry}
      <button onclick={() => onRetry()}>Retry</button>
    {/if}
  </div>
{:else}
  <div class="state">{emptyText}</div>
{/if}

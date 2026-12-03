<script lang="ts">
  import RelativeTime from './RelativeTime.svelte';

  // When a paused schedule fires again: from its release instant, or not before someone resumes it.
  let { pausedUntilUtc }: { pausedUntilUtc: string | null } = $props();
</script>

<!-- One element, so a flex row that holds it never parts the word from its time. -->
<span class="release">
  {#if pausedUntilUtc}
    <span class="dim">resumes</span> <RelativeTime value={pausedUntilUtc} />
  {:else}
    <span class="dim">until resumed</span>
  {/if}
</span>

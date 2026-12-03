<script lang="ts">
  import type { Snippet } from 'svelte';

  let { children, related, relatedNote }: {
    children: Snippet;
    related?: Snippet;
    relatedNote?: Snippet;
  } = $props();
</script>

<div class="detail-workspace detail-layout">
  <div class="detail-main">
    {@render children()}
  </div>
  {#if related}
    <footer class="detail-related">
      <span>Related</span><nav aria-label="Related links">{@render related()}</nav>
      {#if relatedNote}<div class="detail-related-note">{@render relatedNote()}</div>{/if}
    </footer>
  {/if}
</div>

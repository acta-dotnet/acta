<script lang="ts">
  import type { ComponentProps } from 'svelte';
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import OutboxPanel from '../components/OutboxPanel.svelte';

  let { sources }: { sources: ComponentProps<typeof OutboxPanel>['sources'] } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
  {#snippet children()}<OutboxPanel {sources} />{/snippet}
</QueryClientProvider>

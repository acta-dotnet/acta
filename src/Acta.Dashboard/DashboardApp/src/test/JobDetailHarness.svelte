<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import JobDetail from '../routes/JobDetail.svelte';

  let { jobRef }: { jobRef: string } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
  {#snippet children()}<JobDetail {jobRef} />{/snippet}
</QueryClientProvider>

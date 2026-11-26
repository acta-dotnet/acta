<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import JobLineage from '../routes/job-detail/JobLineage.svelte';
  import type { JobDetail, JobLineage as Lineage } from '../routes/job-detail/types.ts';

  let { job, lineage }: { job: JobDetail; lineage: Lineage } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  let panel: { inspect(ref: string): void } | undefined = $state();

  export function inspect(ref: string): void {
    panel?.inspect(ref);
  }
</script>

<QueryClientProvider {client}>
  {#snippet children()}<JobLineage bind:this={panel} {job} {lineage} />{/snippet}
</QueryClientProvider>

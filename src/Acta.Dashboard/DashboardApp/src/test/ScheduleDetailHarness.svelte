<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import ScheduleDetail from '../routes/ScheduleDetail.svelte';

  let { jobNamespace, jobName, scheduleName }: { jobNamespace: string; jobName: string; scheduleName: string } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
  {#snippet children()}<ScheduleDetail {jobNamespace} {jobName} {scheduleName} />{/snippet}
</QueryClientProvider>

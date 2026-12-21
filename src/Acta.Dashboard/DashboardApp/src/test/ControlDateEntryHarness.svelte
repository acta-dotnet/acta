<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import ScheduleControls from '../components/ScheduleControls.svelte';

  let { kind }: { kind: 'schedule' | 'schedule-editor' } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
  {#snippet children()}
    {#if kind === 'schedule-editor'}
      <ScheduleControls
        jobNamespace="billing"
        jobName="invoice"
        scheduleName="daily"
        status="active"
        mode="editor" />
    {:else}
      <ScheduleControls
        jobNamespace="billing"
        jobName="invoice"
        scheduleName="daily"
        status="active"
        mode="actions" />
    {/if}
  {/snippet}
</QueryClientProvider>

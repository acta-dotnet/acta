<script lang="ts">
  import { QueryClient } from '@tanstack/query-core';
  import { QueryClientProvider } from '@tanstack/svelte-query';
  import JobControls from '../components/JobControls.svelte';

  let { status, version, descendantsMayRemain = false, onChanged = () => {} }: {
    status: string;
    version: number;
    descendantsMayRemain?: boolean;
    onChanged?: () => void;
  } = $props();
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
</script>

<QueryClientProvider {client}>
  {#snippet children()}<JobControls jobRef="job_test" {status} {version} {descendantsMayRemain} {onChanged} />{/snippet}
</QueryClientProvider>
